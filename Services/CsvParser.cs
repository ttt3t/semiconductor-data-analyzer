using System.Globalization;
using System.IO;
using System.Text;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public sealed partial class CsvParseResult
{
    internal bool ProjectedRows { get; set; }
    internal bool IsYieldProjection { get; set; }
    public string SourceDescription { get; set; } = "";
    public string ImportWarning { get; set; } = "";
    public StdfFileMetadata? StdfMetadata { get; set; }
    internal IReadOnlyDictionary<string, StdfWaferIdentity> StdfWaferOrigins { get; set; } = StdfWaferMerge.Empty;
    public List<TestItemData> Items { get; set; } = new();
    // Summary and Run need only the number of unique devices. Keep references to
    // the winning rows in acquisition order until a caller needs the public list.
    private CsvRecord[] _deviceRows = [];
    private List<DeviceInfo>? _devices;
    internal CsvRecord[] DeviceRows
    {
        get => _deviceRows;
        set { _deviceRows = value; _devices = null; }
    }
    internal int DeviceCount => _devices?.Count ?? _deviceRows.Length;
    internal bool MultipleDeviceWafers => _devices != null
        ? _devices.Any(d => d.WaferId != _devices[0].WaferId)
        : _deviceRows.Any(d => d.WaferId != _deviceRows[0].WaferId);
    internal IEnumerable<DeviceInfo> DeviceProjection => _devices ?? _deviceRows.Select(r => new DeviceInfo
    {
        Lot = r.Lot.Trim(), WaferId = r.WaferId, SerialNumber = r.SerialNumber, X = r.X, Y = r.Y,
        Site = r.Site, Result = r.Result, SBin = r.SBin, HBin = r.HBin
    });
    public List<DeviceInfo> Devices
    {
        get => _devices ??= DeviceProjection.ToList();
        set { _devices = value; _deviceRows = []; }
    }
    public List<CsvRecord> Records { get; set; } = new();
    private List<CsvRecord>? _wafersSource;
    private int _wafersRecordCount = -1;
    private IReadOnlyList<string>? _wafersCache;
    internal void CacheWafers(IEnumerable<string> wafers)
    {
        _wafersSource = Records;
        _wafersRecordCount = Records.Count;
        _wafersCache = wafers.Distinct(StringComparer.Ordinal).ToArray();
    }
    public IReadOnlyList<string> Wafers
    {
        get
        {
            if (_wafersCache == null || !ReferenceEquals(_wafersSource, Records) || _wafersRecordCount != Records.Count)
            {
                _wafersSource = Records;
                _wafersRecordCount = Records.Count;
                _wafersCache = Records.Select(r => r.WaferId).Distinct().ToArray();
            }
            return _wafersCache;
        }
    }
}

public static class CsvParser
{
    public static CsvParseResult Parse(string csvPath, AnalyzerConfig config, Action<string>? progress = null)
        => Parse(csvPath, config, progress, default);

    public static CsvParseResult Parse(string csvPath, AnalyzerConfig config, Action<string>? progress, CancellationToken cancellationToken)
        => ParseCore(csvPath, config, progress, cancellationToken, false);

    internal static CsvParseResult ParseCore(string csvPath, AnalyzerConfig config, Action<string>? progress,
        CancellationToken cancellationToken, bool yieldOnly, Action<CsvRecord>? yieldRow = null)
    {
        if (!cancellationToken.CanBeCanceled) cancellationToken = AnalysisOperation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        if (IntegratedCsvService.IsIntegrated(csvPath))
        {
            return IntegratedCsvService.LoadCore(csvPath, yieldOnly ? config : null, yieldRow);
        }
        Encoding encoding;
        try { encoding = CsvText.EncodingFor(config.EncodingName); }
        catch { encoding = Encoding.UTF8; }

        using var input = SourceFileReader.Open(csvPath);
        var stamp = new SourceFileStamp(input);
        // Keep only definition rows. A first pass preserves validation against the
        // widest row without retaining the whole file and a second split-string copy.
        var headerRows = new HashSet<int>(new[] { config.LowLimitRow,
            config.HighLimitRow, config.UnitRow, config.TestNumberRow, config.SBinRow, config.HBinRow });
        var nameRows = CsvText.NameRows(config);
        headerRows.UnionWith(nameRows);
        var definitionSignatures = new List<ulong>();
        var rows = new Dictionary<int, string[]>();
        int rowCount = 0, maxCols = 0;
        using (ImportProgress.Stage(0, .25, "扫描 CSV 定义"))
        using (var reader = new StreamReader(input, encoding, true, 65536, leaveOpen: true))
            foreach (string line in CsvText.ReadRecords(reader, config.HasQuotedFields, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                rowCount++;
                if ((rowCount & 255) == 0) ImportProgress.Report((double)input.Position / Math.Max(1, input.Length));
                maxCols = Math.Max(maxCols, CountColumns(line, config.Delimiter, config.HasQuotedFields));
                if (headerRows.Contains(rowCount) || (config.SkipRepeatedHeaders && rowCount < config.DataStartRow))
                {
                    var cells = ParseLine(line, config.Delimiter, config.HasQuotedFields);
                    if (headerRows.Contains(rowCount)) rows[rowCount - 1] = cells;
                    if (rowCount < config.DataStartRow) definitionSignatures.Add(CsvText.Signature(cells));
                }
            }
        stamp.Validate(input);
        if (rowCount < config.DataStartRow)
            throw new InvalidDataException($"CSV 行数不足，需要至少 {config.DataStartRow} 行");
        var identityColumns = new HashSet<int>();
        foreach (var (name, column) in new[]
        {
            (nameof(config.SerialNumberColumn), config.SerialNumberColumn),
            (nameof(config.XColumn), config.XColumn), (nameof(config.YColumn), config.YColumn),
            (nameof(config.SiteColumn), config.SiteColumn), (nameof(config.WaferColumn), config.WaferColumn),
            (nameof(config.SBinColumn), config.SBinColumn), (nameof(config.HBinColumn), config.HBinColumn),
            (nameof(config.ProductColumn), config.ProductColumn), (nameof(config.ProgramColumn), config.ProgramColumn),
            (nameof(config.LotColumn), config.LotColumn)
        })
        {
            if (column > maxCols)
                throw new InvalidDataException($"{name} ({column}) 超出 CSV 实际列数 ({maxCols})，请修正列号或将未使用的列设为 0。");
            if (column > 0) identityColumns.Add(column);
        }
        if (maxCols < config.TestItemStartColumn)
            throw new InvalidDataException($"CSV 实际列数 ({maxCols}) 小于配置的 TestItemStartColumn ({config.TestItemStartColumn})");
        if (config.TestItemColumns.Any(c => c < 1 || c > maxCols))
            throw new InvalidDataException("TestItemColumns 中的测项列号超出 CSV 实际列数。");

        var nameHeaders = nameRows.Select(r => GetRow(rows, r - 1)).ToArray();
        var nameSignatures = nameHeaders.Select((h, i) => (Signature: CsvText.Signature(h), Row: nameRows[i]))
            .GroupBy(p => p.Signature).ToDictionary(g => g.Key, g => g.Min(p => p.Row));
        var nameAnchors = nameHeaders.Select(h =>
        {
            int col = Array.FindIndex(h, s => !string.IsNullOrWhiteSpace(s));
            return (Column: col, Value: col < 0 ? "" : h[col].Trim());
        }).Where(a => a.Column >= 0).ToArray();
        var lowRow = config.LowLimitRow > 0 ? GetRow(rows, config.LowLimitRow - 1) : null;
        var highRow = config.HighLimitRow > 0 ? GetRow(rows, config.HighLimitRow - 1) : null;
        var unitRow = config.UnitRow > 0 ? GetRow(rows, config.UnitRow - 1) : null;
        var testNumberRow = config.TestNumberRow > 0 ? GetRow(rows, config.TestNumberRow - 1) : null;
        var sbinHeaderRow = config.SBinRow > 0 ? GetRow(rows, config.SBinRow - 1) : null;
        var hbinHeaderRow = config.HBinRow > 0 ? GetRow(rows, config.HBinRow - 1) : null;

        var items = new List<TestItemData>();
        var nameCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var parentNames = new string[nameHeaders.Length];

        var measurementColumns = config.TestItemColumns.Count > 0 ? config.TestItemColumns.Select(c => c - 1)
            : Enumerable.Range(config.TestItemStartColumn - 1, maxCols - config.TestItemStartColumn + 1);
        foreach (int col in measurementColumns)
        {
            if (identityColumns.Contains(col + 1)) continue;
            var parts = new List<string>();
            for (int h = 0; h < nameHeaders.Length; h++)
            {
                string part = GetCell(nameHeaders[h], col).Trim();
                if (h < nameHeaders.Length - 1)
                {
                    if (part.Length > 0)
                    {
                        if (part != parentNames[h]) Array.Clear(parentNames, h + 1, parentNames.Length - h - 1);
                        parentNames[h] = part;
                    }
                    else part = parentNames[h] ?? "";
                }
                if (part.Length > 0 && !parts.Contains(part, StringComparer.Ordinal)) parts.Add(part);
            }
            // Retain vertically merged explicit names, but not columns consisting only
            // of an inherited horizontal group label.
            if (!nameHeaders.Any(h => GetCell(h, col).Trim().Length > 0)) continue;
            string name = string.Join(" / ", parts);
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (!nameCount.TryGetValue(name, out _))
                nameCount[name] = 0;
            nameCount[name]++;
            string displayName = nameCount[name] > 1 ? $"{col + 1}_{name}" : name;
            var lower = DatasetService.ParseLimit(GetCell(lowRow, col));
            var upper = DatasetService.ParseLimit(GetCell(highRow, col));

            items.Add(new TestItemData
            {
                ColumnIndex = col,
                Name = name,
                DisplayName = displayName,
                TestNumber = GetCell(testNumberRow, col).Trim(),
                SBin = GetCell(sbinHeaderRow, col).Trim(),
                HBin = GetCell(hbinHeaderRow, col).Trim(),
                Unit = GetCell(unitRow, col).Trim(),
                LowLimit = lower.Number, HighLimit = upper.Number,
                NonNumericLowLimitText = lower.Text, NonNumericHighLimitText = upper.Text
            });
        }

        if (items.Count == 0)
            throw new InvalidDataException("未解析到任何有效测试项");

        var records = new List<CsvRecord>(yieldRow == null ? Math.Max(0, rowCount - config.DataStartRow + 1) : 0);
        int processed = 0;
        var schema = new MeasurementSchema(items.Select(i => i.Id));
        string waferId = Path.GetFileNameWithoutExtension(csvPath);
        string unannotatedWaferId = $"{waferId} (未标注 wafer)";
        var projection = yieldOnly ? new YieldReadProjection(items, config, yieldRow) : null;
        var rawStore = yieldOnly ? null : new RawMeasurementStore();
        try
        {
            using var readProgress = ImportProgress.Stage(.25, 1, "");
            progress?.Invoke("正在读取数据行...");
            stamp.Validate(input);
            input.Position = 0;
            using var dataReader = new StreamReader(input, encoding, true, 65536, leaveOpen: true);
            var rowCells = new List<string>(maxCols);
            var quoteBuffer = new StringBuilder(64);
            var rawMeasurements = new string?[items.Count];
            int skippedHeaders = 0;
            using var dataRows = CsvText.ReadRecords(dataReader, config.HasQuotedFields, cancellationToken).GetEnumerator();
            for (int r = 1; r < config.DataStartRow; r++) dataRows.MoveNext();
            var replay = new Queue<string>();
            bool Next(out string line)
            {
                if (replay.Count > 0) { line = replay.Dequeue(); return true; }
                if (dataRows.MoveNext()) { line = dataRows.Current; return true; }
                line = ""; return false;
            }
            using (ImportProgress.Stage(0, .65, "读取 CSV 测量值"))
            while (Next(out string line))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((processed++ & 255) == 0) ImportProgress.Report((double)input.Position / Math.Max(1, input.Length));
                ParseLineInto(line, config.Delimiter, config.HasQuotedFields, rowCells, quoteBuffer);
                if (config.SkipRepeatedHeaders)
                {
                    bool possibleHeader = false;
                    foreach (var anchor in nameAnchors)
                        if (GetCell(rowCells, anchor.Column).Trim() == anchor.Value) { possibleHeader = true; break; }
                    if (possibleHeader)
                    {
                        ulong signature = CsvText.Signature(rowCells);
                        if (nameSignatures.TryGetValue(signature, out int headerRow))
                        {
                            // Only discard a complete matching definition block. Look-ahead is replayed
                            // on mismatch, so real values equal to an LSL/USL row are never swallowed.
                            int following = config.DataStartRow - headerRow - 1;
                            var ahead = new List<string>();
                            bool complete = following <= 256;
                            if (complete)
                                for (int offset = 1; offset <= following; offset++)
                                {
                                    if (!Next(out string next)) { complete = false; break; }
                                    ahead.Add(next);
                                    if (CsvText.Signature(ParseLine(next, config.Delimiter, config.HasQuotedFields)) != definitionSignatures[headerRow + offset - 1])
                                    { complete = false; break; }
                                }
                            if (!complete) replay = new Queue<string>(ahead.Concat(replay));
                            skippedHeaders += 1 + (complete ? ahead.Count : 0);
                            continue;
                        }
                    }
                }

                string sn = GetCell(rowCells, config.SerialNumberColumn - 1);
                string site = GetCell(rowCells, config.SiteColumn - 1).Trim();
                int? x = config.XColumn > 0 ? ParseIntOrNull(GetCell(rowCells, config.XColumn - 1)) : null;
                int? y = config.YColumn > 0 ? ParseIntOrNull(GetCell(rowCells, config.YColumn - 1)) : null;
                string sbin = config.SBinColumn > 0 ? GetCell(rowCells, config.SBinColumn - 1).Trim() : "";
                string hbin = config.HBinColumn > 0 ? GetCell(rowCells, config.HBinColumn - 1).Trim() : "";

                string Context(int column, string fallback)
                {
                    if (column <= 0) return fallback;
                    string cell = GetCell(rowCells, column - 1);
                    return string.IsNullOrWhiteSpace(cell) ? fallback : cell.Trim();
                }

                for (int i = 0; i < items.Count; i++)
                    rawMeasurements[i] = GetCell(rowCells, items[i].ColumnIndex);

                string rowWafer;
                if (config.WaferColumn == 0) rowWafer = waferId;
                else
                {
                    string wCell = GetCell(rowCells, config.WaferColumn - 1);
                    rowWafer = string.IsNullOrWhiteSpace(wCell) ? unannotatedWaferId : wCell.Trim();
                }

                var record = new CsvRecord
                {
                    WaferId = rowWafer,
                    SerialNumber = sn,
                    X = x,
                    Y = y,
                    Site = site,
                    Product = Context(config.ProductColumn, config.Product),
                    Program = Context(config.ProgramColumn, config.Program),
                    Lot = Context(config.LotColumn, config.Lot),
                    SBin = sbin,
                    HBin = hbin
                };
                if (projection != null) projection.Capture(record, rawMeasurements);
                else record.Measurements = rawStore!.Append(schema, rawMeasurements);
                if (yieldRow == null) records.Add(record);
            }

            stamp.Validate(input);
            rawStore?.Seal();
            CsvParseResult parsed;
            using (ImportProgress.Stage(.65, 1, "建立数值列与芯片索引"))
                parsed = projection != null ? projection.Complete(records) : DatasetService.Build(items, records);
            if (skippedHeaders > 0) parsed.SourceDescription = $"已跳过 {skippedHeaders} 行重复表头";
            progress?.Invoke($"解析完成，共 {items.Count} 个测试项，{parsed.DeviceCount} 颗唯一芯片");
            return parsed;
        }
        catch { rawStore?.Dispose(); throw; }
    }

    private static string[] GetRow(Dictionary<int, string[]> rows, int index)
    {
        if (!rows.TryGetValue(index, out var row))
            throw new InvalidDataException($"配置的行号超出 CSV 实际行数 (需要第 {index + 1} 行)");
        return row;
    }

    private static int CountColumns(string line, char delimiter, bool hasQuoted)
    {
        int count = 1;
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (hasQuoted && line[i] == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') i++;
                else inQuotes = !inQuotes;
            }
            else if (line[i] == delimiter && !inQuotes) count++;
        }
        return count;
    }

    private static string GetCell(string[]? row, int col)
    {
        if (row == null || col < 0 || col >= row.Length) return "";
        return row[col];
    }

    private static string GetCell(List<string> row, int col)
    {
        if ((uint)col >= (uint)row.Count) return "";
        return row[col];
    }

    internal static string[] ParseLine(string line, char delimiter, bool hasQuoted, int maxColumns = int.MaxValue)
    {
        if (!hasQuoted && maxColumns == int.MaxValue)
            return line.Split(delimiter);

        var result = new List<string>();
        var sb = new StringBuilder();
        ParseLineInto(line, delimiter, hasQuoted, result, sb, maxColumns);
        return result.ToArray();
    }

    private static void ParseLineInto(string line, char delimiter, bool hasQuoted, List<string> result, StringBuilder sb,
        int maxColumns = int.MaxValue)
    {
        result.Clear();
        if (!hasQuoted)
        {
            int start = 0;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == delimiter)
                {
                    int len = i - start;
                    result.Add(len == 0 ? "" : line.Substring(start, len));
                    if (result.Count == maxColumns) return;
                    start = i + 1;
                }
            }
            int tailLen = line.Length - start;
            result.Add(tailLen == 0 ? "" : line.Substring(start, tailLen));
            return;
        }

        sb.Clear();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == delimiter && !inQuotes)
            {
                result.Add(sb.Length == 0 ? "" : sb.ToString());
                if (result.Count == maxColumns) return;
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }
        result.Add(sb.Length == 0 ? "" : sb.ToString());
    }

    private static int? ParseIntOrNull(string s)
    {
        if (int.TryParse(s.AsSpan().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        return null;
    }
}
