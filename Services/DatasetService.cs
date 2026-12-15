using System.Buffers;
using System.Globalization;
using System.IO;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public sealed record ImportOptions(bool SameWafer, string TargetWafer, bool MatchByNumber, bool UseNewLimits,
    bool PreserveWaferNames = false, bool AutoMatch = false, bool AutoWafer = false);
public sealed record CsvImportSource(string Path, ImportOptions? Options = null,
    StdfImportMode StdfMode = StdfImportMode.Standard, string ConfigText = "", string? WaferOverride = null,
    string? LotOverride = null, bool ShowLotInWafer = false, string? ArchiveEntry = null, string? Worksheet = null,
    string? RegistrationId = null)
{
    internal string StepTemperature { get; init; } = "";
}

public static partial class DatasetService
{
    public static CsvParseResult SelectRetests(CsvParseResult data, RetestMode mode, AnalyzerConfig? config = null)
    {
        AnalysisOperation.CheckCancellation();
        if (mode == RetestMode.All) return data;
        var records = SelectRetestRecords(data.Records, mode, config);
        if (ReferenceEquals(records, data.Records)) return data;
        var result = CreateView(data, records);
        result.SourceDescription = data.SourceDescription;
        result.SerialNumberNotice = data.SerialNumberNotice;
        result.ReassignedSerialNumberCount = data.ReassignedSerialNumberCount;
        return result;
    }

    internal enum ChipIdKind : byte { Coordinates, Serial, Uuid, Record }
    internal readonly record struct ChipIdentity(string Lot, string Wafer, int? X, int? Y, ChipIdKind Kind, string? Id);

    internal static ChipIdentity ChipKey(CsvRecord record)
    {
        string lot = record.Lot.Trim();
        string wafer = record.IsFtIdentity ? "" : record.WaferId;
        if (record.IsFtIdentity && !record.UseFtSerialIdentity)
            return !string.IsNullOrWhiteSpace(record.RetestUuid)
                ? new(lot, wafer, null, null, ChipIdKind.Uuid, record.RetestUuid)
                : new(lot, wafer, null, null, ChipIdKind.Record, record.Id);
        if (!record.IsFtIdentity && record.X.HasValue && record.Y.HasValue)
            return new(lot, wafer, record.X, record.Y, ChipIdKind.Coordinates, null);
        string serial = record.ChipSerialNumber.Trim();
        return serial.Length != 0
            ? new(lot, wafer, null, null, ChipIdKind.Serial, serial)
            : new(lot, wafer, null, null, ChipIdKind.Record, record.Id);
    }

    private static ChipIdentity DeviceKey(CsvRecord record) =>
        record.IsFtIdentity || record.X.HasValue && record.Y.HasValue ? ChipKey(record) :
            new(record.Lot.Trim(), record.WaferId, record.X, record.Y, ChipIdKind.Record, record.Id);

    // Export needs raw record selection only, without rebuilding every numeric column.
    public static List<CsvRecord> SelectRetestRecords(List<CsvRecord> source, RetestMode mode, AnalyzerConfig? config = null)
    {
        if (mode == RetestMode.Last && config?.PreferGoodRetest == true)
            return RetestPreference.SelectWhole(source, mode, config);
        if (mode == RetestMode.All) return source;
        if (mode != RetestMode.First && mode != RetestMode.Last && mode != RetestMode.OnlyRetests)
            throw new ArgumentOutOfRangeException(nameof(mode));
        // Build acquisition chains in selection order. Unique chips only need a row
        // number. Allocate the links only when a physical chip is actually repeated.
        var heads = new Dictionary<ChipIdentity, int>(source.Count);
        int[]? next = null;
        for (int i = 0; i < source.Count; i++)
        {
            if ((i & 1023) == 0) AnalysisOperation.CheckCancellation();
            int row = mode == RetestMode.Last ? i : source.Count - 1 - i;
            ref int head = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                heads, ChipKey(source[row]), out bool repeated);
            if (repeated)
            {
                next ??= new int[source.Count];
                next[row] = head + 1;
            }
            head = row;
        }
        if (next == null)
            return mode == RetestMode.OnlyRetests ? new List<CsvRecord>() : source;
        var selected = new MeasurementCollection?[source.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (int head in heads.Values)
        {
            AnalysisOperation.CheckCancellation();
            if (next[head] == 0)
            {
                if (mode != RetestMode.OnlyRetests) selected[head] = source[head].Measurements;
                continue;
            }
            seen.Clear();
            for (int row = head; row >= 0; row = next[row] - 1)
            {
                AnalysisOperation.CheckCancellation();
                var measurements = source[row].Measurements.SelectKeys(key =>
                {
                    bool first = seen.Add(key);
                    return mode == RetestMode.OnlyRetests ? !first : first;
                });
                if (measurements.Count > 0) selected[row] = measurements;
            }
        }
        var records = new List<CsvRecord>();
        for (int row = 0; row < source.Count; row++)
        {
            if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
            if (selected[row] is not { } measurements) continue;
            var record = source[row];
            if (!ReferenceEquals(measurements, record.Measurements))
            {
                record = CloneRecord(record);
                record.Measurements = measurements;
            }
            records.Add(record);
        }
        return records;
    }

    public static bool TryValue(string text, out double value) =>
        TryValue(text.AsSpan(), out value);

    public static bool TryValue(ReadOnlySpan<char> text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    internal static (double? Number, string? Text) ParseLimit(string field)
    {
        string text = field.Trim();
        if (text.Length == 0) return (null, null);
        return TryValue(text, out double value) ? (value, null) : (null, text);
    }

    public static CsvParseResult Build(List<TestItemData> items, List<CsvRecord> records) => Build(items, records, null);

    // Only the parser's unmodified native schema can share R4 storage. Merged, converted
    // and text inputs use the ordinary double path even if an item originated in STDF.
    internal static CsvParseResult Build(List<TestItemData> items, List<CsvRecord> records, RawMeasurementStore? nativeStdf)
    {
        AnalysisOperation.CheckCancellation();
        var byId = new Dictionary<string, TestItemData>(items.Count, StringComparer.Ordinal);
        foreach (var item in items) byId.Add(item.Id, item);
        // Manual/imported records can start as dictionaries; loaded datasets never
        // retain those raw strings. All test columns share this one row table.
        RawMeasurementStore? rawStore = null;
        try
        {
            MeasurementSchema? fallbackSchema = null;
            string?[]? tempValues = null;
            foreach (var record in records)
                if (!record.Measurements.IsOnDisk)
                {
                    if (record.Measurements.Keys.Any(key => !byId.ContainsKey(key)))
                        throw new InvalidDataException("测量记录引用了不存在的测试项。");
                    rawStore ??= new RawMeasurementStore();
                    fallbackSchema ??= new MeasurementSchema(items.Select(i => i.Id));
                    tempValues ??= new string?[fallbackSchema.Keys.Length];
                    for (int i = 0; i < fallbackSchema.Keys.Length; i++)
                        tempValues[i] = record.Measurements.TryGetValue(fallbackSchema.Keys[i], out var text) ? text : null;
                    record.Measurements = rawStore.Append(fallbackSchema, tempValues);
                }
            rawStore?.Seal();
        }
        catch { rawStore?.Dispose(); throw; }

        var storage = AnalysisOperation.Storage;
        var disk = storage.Enabled && records.Count > 0 && items.Count > 0
            ? new SsdColumns(storage.Temporary("columns"), records.Count, items.Count, records[0].Measurements.RawStore,
                nativeStdf: nativeStdf != null) : null;
        var stores = disk == null ? null : new HashSet<RawMeasurementStore>();
        if (stores != null && records[0].Measurements.RawStore is { } firstStore) stores.Add(firstStore);
        var shared = disk == null ? null : new SsdTextPool();
        for (int index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (disk != null) item.Values.InitializeSsd(records, item.Id, disk, index);
            else item.Values.Initialize(records, item.Id, item.IsStdfMeasurement);
            item.Errors.Reset(disk != null ? records : null);
        }
        var devices = new Dictionary<ChipIdentity, CsvRecord>(records.Count);
        TestItemData[]? defaultItemsArray = null;
        MeasurementSchema? lastSchema = null;
        TestItemData[]? lastSchemaItems = null;
        Dictionary<MeasurementSchema, TestItemData[]>? schemaCache = null;
        byte[]? rowBuffer = null;

        try
        {
            for (int row = 0; row < records.Count; row++)
            {
                AnalysisOperation.CheckCancellation();
                if ((row & 255) == 0) ImportProgress.Report((double)row / records.Count);
                disk?.StartRow(row);
                var record = records[row];
                bool rawBlank = true;
                var measurements = record.Measurements;
                if (disk != null)
                {
                    if (measurements.RawStore is { } store && stores!.Add(store)) disk.Attach(store);
                    record.WaferId = shared!.Get(record.WaferId);
                    record.Site = shared.Get(record.Site);
                    record.HBin = shared.Get(record.HBin);
                    record.SBin = shared.Get(record.SBin);
                    record.Lot = shared.Get(record.Lot);
                    record.Product = shared.Get(record.Product);
                    record.Program = shared.Get(record.Program);
                }
                if (measurements.Count > 0 || disk?.NativeStdf == true)
                {
                    var recordSchema = measurements.Schema!;
                    if (!ReferenceEquals(recordSchema, lastSchema))
                    {
                        lastSchema = recordSchema;
                        if (schemaCache != null && schemaCache.TryGetValue(recordSchema, out var mapped))
                        {
                            lastSchemaItems = mapped;
                        }
                        else
                        {
                            bool matchesIdentityOrder = recordSchema.Keys.Length == items.Count;
                            if (matchesIdentityOrder)
                            {
                                for (int i = 0; i < items.Count; i++)
                                    if (recordSchema.Keys[i] != items[i].Id) { matchesIdentityOrder = false; break; }
                            }
                            if (matchesIdentityOrder)
                            {
                                lastSchemaItems = defaultItemsArray ??= items.ToArray();
                            }
                            else
                            {
                                var resolved = new TestItemData[recordSchema.Keys.Length];
                                for (int i = 0; i < recordSchema.Keys.Length; i++)
                                {
                                    if (!byId.TryGetValue(recordSchema.Keys[i], out var targetItem))
                                        throw new InvalidDataException("测量记录引用了不存在的测试项。");
                                    resolved[i] = targetItem;
                                }
                                lastSchemaItems = resolved;
                            }
                            (schemaCache ??= new())[recordSchema] = lastSchemaItems;
                        }
                    }

                    var rawRow = measurements.ReadRow(ref rowBuffer);
                    if (disk?.NativeStdf == true)
                    {
                        disk.SetStdfRow(row, rawRow.StdfNumbers);
                        measurements.SetStdfRow(row);
                    }
                    var schemaItems = lastSchemaItems!;
                    for (int col = 0; col < schemaItems.Length; col++)
                    {
                        if (!measurements.PresentAt(col)) continue;
                        var item = schemaItems[col];
                        if (rawRow.IsNumeric(col))
                        {
                            rawBlank = false;
                            item.Values.SetRow(row, rawRow.ReadNumeric(col));
                        }
                        else
                        {
                            var raw = rawRow.RawTextSpan(col);
                            rawBlank &= raw.IsWhiteSpace();
                            if (TryValue(raw, out double value))
                                item.Values.SetRow(row, value);
                            else if (!raw.SequenceEqual(StdfParser.NotApplicableValue))
                                item.Errors.AddRow(row, record);
                        }
                    }
                }

                // A completely blank CSV row is an error, not a physical device.
                bool blank = rawBlank && !record.X.HasValue && !record.Y.HasValue &&
                    string.IsNullOrWhiteSpace(record.ChipSerialNumber) &&
                    string.IsNullOrWhiteSpace(record.Site) &&
                    string.IsNullOrWhiteSpace(record.SBin) &&
                    string.IsNullOrWhiteSpace(record.HBin);
                if (blank) continue;
                devices[DeviceKey(record)] = record;
            }
        }
        finally
        {
            if (rowBuffer != null) ArrayPool<byte>.Shared.Return(rowBuffer);
        }

        disk?.Finish();
        if (disk?.NativeStdf == true) nativeStdf!.UseStdfColumns(disk);
        foreach (var item in items) { item.Values.Complete(); item.Errors.Complete(); }
        return new CsvParseResult { Items = items, Records = records, DeviceRows = devices.Values.ToArray() };
    }

    public static CsvParseResult LoadSources(IReadOnlyList<CsvImportSource> sources, AnalyzerConfig config)
    {
        if (sources.Count == 0) throw new InvalidDataException("没有可重新读取的数据文件。");
        return ReadSources(null, sources, config);
    }

    /// <summary>Append in explicit order, then build columns once. The active dataset is never mutated.</summary>
    public static CsvParseResult AppendSources(CsvParseResult existing, IReadOnlyList<CsvImportSource> sources,
        AnalyzerConfig config)
    {
        if (sources.Count == 0) throw new InvalidDataException("请至少选择一个追加文件。");
        return ReadSources(existing, sources, config);
    }

    internal static CsvParseResult ReadSources(CsvParseResult? existing, IReadOnlyList<CsvImportSource> sources,
        AnalyzerConfig config, IReadOnlyDictionary<string, int[]>? selectedRows = null)
    {
        bool merge = existing != null || sources.Count > 1;
        // Weight batch reading by input bytes, rather than letting a tiny file count as much as a large one.
        double[] weights = sources.Select(s =>
        {
            if (!ImportProgress.IsActive) return 1.0;
            try { return (double)Math.Max(1, new FileInfo(s.Path).Length); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 1.0; }
        }).ToArray();
        double total = weights.Sum(), consumed = 0, readEnd = merge ? .9 : 1;
        var result = existing;
        var identityWarnings = new List<string>();
        if (existing?.MissingUuidCount > 0) identityWarnings.Add(existing.RetestIdentityNotice);
        using var cacheBatch = new SsdStorage.CacheBatch(AnalysisOperation.Storage);
        using var tarBatch = new TarImportBatch(sources);
        for (int i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            AnalysisOperation.CheckCancellation();
            try
            {
                using var fileProgress = ImportProgress.Stage(readEnd * consumed / total,
                    i + 1 == sources.Count ? readEnd : readEnd * (consumed + weights[i]) / total, $"文件 {i + 1}/{sources.Count}");
                CsvParseResult incoming;
                using (ImportProgress.Stage(0, .96, "")) incoming = ParseSource(source, config, tarBatch,
                    selectedRows?[source.RegistrationId!]);
                if (selectedRows != null && !incoming.ProjectedRows)
                {
                    // Use the original file positions before merge assigns new record IDs and display serials.
                    var positions = selectedRows[source.RegistrationId!];
                    if (positions[^1] >= incoming.Records.Count)
                        throw new InvalidDataException("跨温记录位置已变化，请重新扫描。");
                    var records = positions.Select(index => incoming.Records[index]).ToList();
                    incoming = Build(incoming.Items.Select(CloneItem).ToList(), records);
                    incoming.RetestIdentitySignature = RetestIdentityService.Signature(config);
                }
                if (incoming.MissingUuidCount > 0)
                    identityWarnings.Add($"{ImportContainerService.DisplayName(source)}：{incoming.RetestIdentityNotice}");
                using (ImportProgress.Stage(.96, 1, "合并文件定义"))
                    result = result == null ? incoming : MergeDefinitions(result, incoming, source.Options ??
                        throw new InvalidDataException("追加文件缺少导入选项。"), reuseBatch: !ReferenceEquals(result, existing));
                ImportProgress.Report(1, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new InvalidDataException($"文件“{ImportContainerService.DisplayName(source)}”导入失败：{ex.Message}", ex); }
            consumed += weights[i];
        }
        if (!merge) return result!;
        using var mergeProgress = ImportProgress.Stage(.9, 1, "建立合并数据列与索引");
        var merged = CompleteMerge(result!);
        if (config.TestMode == TestAnalysisMode.FT)
        {
            // Check ambiguity on the union of definitions. Keep each file's original UUID and sentinels.
            _ = RetestIdentityService.CreateReader(merged.Items, config);
            merged.RetestIdentitySignature = RetestIdentityService.Signature(config);
            if (merged.MissingUuidCount > 0)
                merged.RetestIdentityNotice = $"FT UUID：{merged.MissingUuidCount:N0} / {merged.Records.Count:N0} 条记录缺少身份，已独立保留。\n" +
                    string.Join("\n", identityWarnings);
        }
        return merged;
    }

    public static CsvParseResult Merge(CsvParseResult existing, CsvParseResult incoming, ImportOptions options)
        => CompleteMerge(MergeDefinitions(existing, incoming, options));

    private static CsvParseResult MergeDefinitions(CsvParseResult existing, CsvParseResult incoming, ImportOptions options, bool reuseBatch = false)
    {
        string MatchNumber(TestItemData item) => item.UnitMergeNumber ?? item.TestNumber;
        string BaseNumber(TestItemData item) => long.TryParse(TestNumberLabel.Base(MatchNumber(item)), out long number)
            ? number.ToString(CultureInfo.InvariantCulture) : TestNumberLabel.Base(MatchNumber(item));
        if (options.AutoMatch)
        {
            bool uniqueNumbers = new[] { existing.Items, incoming.Items }.All(items => items.All(i => MatchNumber(i).Trim().Length > 0) &&
                items.GroupBy(i => long.TryParse(MatchNumber(i).Trim(), out long n) ? n.ToString(CultureInfo.InvariantCulture) : MatchNumber(i).Trim(), StringComparer.OrdinalIgnoreCase).All(g => !g.Skip(1).Any() ||
                    g.All(i => i.UnitMergeSlot > 0) && g.Select(i => (i.Name, i.StdfChannel, i.UnitMergeSlot)).Distinct().Count() == 1));
            options = options with { MatchByNumber = uniqueNumbers };
        }
        if (incoming.Records.Count == 0) throw new InvalidDataException("新文件没有可导入的测试记录。");
        if (options.SameWafer && options.TargetWafer.Length == 0)
        {
            if (existing.Wafers.Count != 1)
                throw new InvalidDataException("合并到首个文件时，首个文件必须仅包含一片晶圆；请改选不同 wafer。");
            options = options with { TargetWafer = existing.Wafers[0] };
        }
        if (options.SameWafer && (!existing.Wafers.Contains(options.TargetWafer) || incoming.Wafers.Count != 1))
            throw new InvalidDataException("同 wafer 导入需要选择已有 wafer，且新文件只能包含一个 wafer。");
        var ambiguousNumbers = existing.Items.Concat(incoming.Items).Where(i => TestNumberLabel.IsQualified(MatchNumber(i)))
            .Select(BaseNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var slots = new Dictionary<TestItemData, int>();
        foreach (var list in new[] { existing.Items, incoming.Items })
            foreach (var group in list.GroupBy(i => (Base: BaseNumber(i), i.Name, i.StdfChannel)))
            {
                int slot = 0;
                foreach (var item in group.OrderBy(i => i.ColumnIndex))
                {
                    slots[item] = item.UnitMergeSlot > 0 ? item.UnitMergeSlot : slot + 1;
                    slot = Math.Max(slot, slots[item]);
                }
            }
        var duplicateNames = new[] { existing.Items, incoming.Items }.SelectMany(list =>
                list.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Select(i => (Number: BaseNumber(i), i.StdfChannel, Slot: slots[i])).Distinct().Skip(1).Any()).Select(g => g.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Key(TestItemData item)
        {
            string key = (options.MatchByNumber ? MatchNumber(item) : item.Name).Trim();
            if (key.Length == 0) throw new InvalidDataException("匹配依据存在空值，请改用另一种测试项匹配方式。");
            // Qualified numbers may differ across files containing only a subset of names.
            // Match the source number + actual name, rather than assigning B[1] to A[1].
            if (options.MatchByNumber && ambiguousNumbers.Contains(BaseNumber(item)) ||
                !options.MatchByNumber && duplicateNames.Contains(item.Name))
                return $"D:{BaseNumber(item)}:{item.Name.Length}:{item.Name}:{item.StdfChannel.Length}:{item.StdfChannel}:{slots[item]}";
            return options.MatchByNumber && long.TryParse(key, out long number) ? number.ToString(CultureInfo.InvariantCulture) : key;
        }
        void CheckUnique(IEnumerable<TestItemData> items)
        {
            var duplicate = items.GroupBy(Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Skip(1).Any() &&
                !(g.All(i => i.UnitMergeSlot > 0) && g.Select(i => i.UnitMergeSlot).Distinct().Count() == 1));
            if (duplicate != null) throw new InvalidDataException($"匹配依据存在重复值“{duplicate.Key}”，请改用另一种匹配方式。");
        }
        CheckUnique(existing.Items); CheckUnique(incoming.Items);
        var items = existing.Items.Select(CloneItem).ToList();
        // Clones retain the same name slots, without changing raw measurements.
        for (int i = 0; i < items.Count; i++) slots[items[i]] = slots[existing.Items[i]];
        foreach (var item in items) item.Unit = UnitConversion.Normalize(item.Unit);
        var byKey = items.GroupBy(Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var itemMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var factors = new Dictionary<string, double>(StringComparer.Ordinal);
        var mappedTargets = new HashSet<string>(StringComparer.Ordinal);
        var unitWarnings = new StdfWarnings();
        int conversions = 0, adoptions = 0, splits = 0;
        static string UnitLabel(string unit) => unit.Length == 0 ? "无单位" : unit;
        void MarkVariant(TestItemData item)
        {
            item.UnitMergeNumber ??= item.TestNumber;
            if (item.UnitMergeSlot == 0) item.UnitMergeSlot = slots[item];
            item.UnitMergeDisplayName ??= item.DisplayName;
            item.DisplayName = item.UnitMergeDisplayName + " [" + UnitLabel(item.Unit) + "]";
        }
        bool Compatible(TestItemData source, TestItemData target, out double factor)
        {
            string unit = UnitConversion.Normalize(source.Unit);
            factor = unit.Length == 0 || target.Unit.Length == 0 ? 1 : UnitConversion.Factor(unit, target.Unit) ?? double.NaN;
            if (!double.IsFinite(factor)) return false;
            if (factor == 1) return true;
            if (options.UseNewLimits && (source.LowLimit.HasValue && !double.IsFinite(source.LowLimit.Value * factor) ||
                source.HighLimit.HasValue && !double.IsFinite(source.HighLimit.Value * factor))) return false;
            for (int i = 0; i < source.Values.Count; i++)
            {
                if ((i & 4095) == 0) AnalysisOperation.CheckCancellation();
                if (!double.IsFinite(source.Values.GetValueAt(i) * factor)) return false;
            }
            return true;
        }
        foreach (var source in incoming.Items)
        {
            AnalysisOperation.CheckCancellation();
            string key = Key(source), sourceUnit = UnitConversion.Normalize(source.Unit);
            byKey.TryGetValue(key, out var candidates);
            var target = candidates?.Where(i => !mappedTargets.Contains(i.Id))
                .OrderByDescending(i => sourceUnit.Length > 0 && i.Unit == sourceUnit)
                .FirstOrDefault(i => Compatible(source, i, out _));
            // STDF may already have separate limit/unit variants before this merge. A subset file
            // can renumber them, so use an unambiguous compatible unit in the same physical channel.
            if (target == null && candidates is { Count: > 0 } && sourceUnit.Length > 0)
            {
                var alternatives = items.Where(i => !mappedTargets.Contains(i.Id) && BaseNumber(i) == BaseNumber(source) &&
                    string.Equals(i.Name, source.Name, StringComparison.OrdinalIgnoreCase) && i.StdfChannel == source.StdfChannel &&
                    Compatible(source, i, out _)).Take(2).ToArray();
                if (alternatives.Length == 1)
                {
                    target = alternatives[0];
                    unitWarnings.AddOnce(key + ":existing-unit:" + target.Id, $"测项“{source.Name}”：按单位关联既有的 {target.Unit} 测项。");
                }
            }
            double factor = 1;
            if (target != null)
            {
                factor = sourceUnit.Length == 0 || target.Unit.Length == 0 ? 1 : UnitConversion.Factor(sourceUnit, target.Unit)!.Value;
                if ((sourceUnit.Length == 0) != (target.Unit.Length == 0))
                {
                    if (target.Unit.Length == 0) target.Unit = sourceUnit;
                    adoptions++;
                    unitWarnings.AddOnce(key + ":empty:" + target.Unit, $"测项“{source.Name}”：空单位按 {target.Unit} 解释，数值不变。");
                    if (target.UnitMergeSlot > 0) MarkVariant(target);
                }
                if (factor != 1)
                {
                    conversions++;
                    unitWarnings.AddOnce(key + ":convert:" + sourceUnit + ":" + target.Unit,
                        $"测项“{source.Name}”：{sourceUnit} → {target.Unit}，测量值乘以 {factor:G6}，采用的新阈值同步换算。");
                }
                else if (source.Unit.Trim() != sourceUnit && sourceUnit.Length > 0)
                    unitWarnings.AddOnce(key + ":alias:" + sourceUnit, $"测项“{source.Name}”：单位写法统一为 {sourceUnit}。");
                if (options.UseNewLimits)
                {
                    target.LowLimit = source.LowLimit * factor; target.HighLimit = source.HighLimit * factor;
                    target.StdfLowLimitDisplay = source.StdfLowLimitDisplay?.ConvertUnits(factor);
                    target.StdfHighLimitDisplay = source.StdfHighLimitDisplay?.ConvertUnits(factor);
                    target.NonNumericLowLimitText = source.NonNumericLowLimitText;
                    target.NonNumericHighLimitText = source.NonNumericHighLimitText;
                }
            }
            else
            {
                target = CloneItem(source); target.Id = Guid.NewGuid().ToString("N");
                slots[target] = slots[source];
                target.Unit = sourceUnit;
                if (candidates is { Count: > 0 })
                {
                    var canonical = candidates[0];
                    foreach (var candidate in candidates) MarkVariant(candidate);
                    target.Name = canonical.Name; target.StdfChannel = canonical.StdfChannel;
                    target.TestNumber = canonical.UnitMergeNumber ?? canonical.TestNumber;
                    target.UnitMergeNumber = canonical.UnitMergeNumber; target.UnitMergeSlot = canonical.UnitMergeSlot;
                    target.UnitMergeDisplayName = canonical.UnitMergeDisplayName; slots[target] = slots[canonical];
                    MarkVariant(target); splits++;
                    unitWarnings.AddOnce(key + ":split:" + sourceUnit, $"测项“{canonical.Name}”：{UnitLabel(canonical.Unit)} 与 {UnitLabel(sourceUnit)} 无法安全合并，已按单位独立保留。");
                }
                string displayName = target.DisplayName;
                int suffix = 2;
                while (items.Any(i => i.DisplayName == target.DisplayName)) target.DisplayName = $"{displayName} ({suffix++})";
                items.Add(target);
                if (candidates == null) byKey.Add(key, candidates = new());
                candidates.Add(target);
            }
            itemMap.Add(source.Id, target.Id);
            factors.Add(source.Id, factor); mappedTargets.Add(target.Id);
        }
        TestNumberLabel.Disambiguate(items);
        var waferMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = existing.Wafers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var automaticTargets = options.AutoWafer ? StdfWaferMerge.Targets(existing) : null;
        foreach (string wafer in incoming.Wafers)
        {
            string name = options.SameWafer ? options.TargetWafer : wafer;
            bool automatic = !options.SameWafer && automaticTargets != null &&
                incoming.StdfWaferOrigins.TryGetValue(wafer, out var identity) && automaticTargets.TryGetValue(identity, out name!);
            if (!automatic && !options.SameWafer) name = wafer;
            if (!options.SameWafer && !automatic && !options.PreserveWaferNames)
            {
                int suffix = 2;
                while (!taken.Add(name)) name = $"{wafer} ({suffix++})";
            }
            waferMap.Add(wafer, name);
        }
        var previousWafers = existing.Wafers;
        var origins = StdfWaferMerge.Merge(existing, incoming, waferMap);
        // Isolate a live dataset once. Further files append to the private batch until commit.
        var records = reuseBatch ? existing.Records : existing.Records.Select(CloneRecord).ToList();
        var schemas = new Dictionary<MeasurementSchema, MeasurementSchema>();
        RawMeasurementStore? fallbackStore = null;
        MeasurementSchema? fallbackSchema = null;
        string?[]? fallbackValues = null;
        MeasurementCollection Remap(MeasurementCollection raw)
        {
            if (raw.Schema is not { } schema)
            {
                if (!raw.Keys.Any(k => factors[k] != 1)) return raw.ToDictionary(p => itemMap[p.Key], p => p.Value);
                fallbackStore ??= new RawMeasurementStore();
                fallbackSchema ??= new MeasurementSchema(incoming.Items.Select(i => itemMap[i.Id]), incoming.Items.Select(i => factors[i.Id]).ToArray());
                fallbackValues ??= new string?[incoming.Items.Count];
                for (int i = 0; i < incoming.Items.Count; i++) fallbackValues[i] = raw.TryGetValue(incoming.Items[i].Id, out string? text) ? text : null;
                return fallbackStore.Append(fallbackSchema, fallbackValues);
            }
            if (!schemas.TryGetValue(schema, out var mapped))
                schemas[schema] = mapped = new MeasurementSchema(schema.Keys.Select(key => itemMap[key]),
                    schema.Keys.Select((key, i) => factors[key] * (schema.UnitFactors?[i] ?? 1)).ToArray());
            return raw.Remap(mapped);
        }
        try
        {
            foreach (var record in incoming.Records)
                records.Add(new CsvRecord
                {
                    WaferId = waferMap[record.WaferId], SerialNumber = record.SerialNumber, X = record.X, Y = record.Y,
                    OriginalSerialNumber = record.OriginalSerialNumber,
                    IsFtIdentity = record.IsFtIdentity, UseFtSerialIdentity = record.UseFtSerialIdentity,
                    RetestUuid = record.RetestUuid, UuidTestNumbers = record.UuidTestNumbers,
                    UuidEncoding = record.UuidEncoding,
                    PreferCachedUuid = record.PreferCachedUuid,
                    Site = record.Site, Result = record.Result, SBin = record.SBin, HBin = record.HBin,
                    Product = record.Product, Program = record.Program, Lot = record.Lot,
                    StdfTestTime = record.StdfTestTime,
                    Measurements = Remap(record.Measurements)
                });
            fallbackStore?.Seal();
        }
        catch { fallbackStore?.Dispose(); throw; }
        string notice = unitWarnings.Messages.Length == 0 ? "" :
            $"单位处理：换算 {conversions} 项、空单位沿用 {adoptions} 项、独立保留 {splits} 项。\n" + string.Join("\n", unitWarnings.Messages);
        var result = new CsvParseResult
        {
            Items = items, Records = records,
            MissingUuidCount = existing.MissingUuidCount + incoming.MissingUuidCount,
            ImportWarning = StdfWarnings.Combine(existing.ImportWarning, incoming.ImportWarning, notice),
            StdfWaferOrigins = origins,
            SerialNumberNotice = string.Join("\n\n", new[] { existing.SerialNumberNotice, incoming.SerialNumberNotice }
                .Where(notice => notice.Length > 0))
        };
        result.CacheMergedWafers(previousWafers.Concat(waferMap.Values));
        return result;
    }

    private static CsvParseResult CompleteMerge(CsvParseResult definitions)
    {
        var merged = Build(definitions.Items, definitions.Records);
        merged.ImportWarning = definitions.ImportWarning;
        merged.StdfWaferOrigins = definitions.StdfWaferOrigins;
        MeasurementDisplay.Configure(merged.Items);
        var labels = merged.Items.Where(i => i.UnitMergeSlot == 0).Select(i => i.DisplayName).ToHashSet(StringComparer.Ordinal);
        foreach (var item in merged.Items.Where(i => i.UnitMergeSlot > 0))
        {
            string label = (item.UnitMergeDisplayName ?? item.Name) + " [" + (item.ShownUnit.Length == 0 ? "无单位" : item.ShownUnit) + "]";
            item.DisplayName = label; int suffix = 2;
            while (!labels.Add(item.DisplayName)) item.DisplayName = $"{label} ({suffix++})";
        }
        string priorNotice = definitions.SerialNumberNotice;
        merged.ReassignedSerialNumberCount = merged.Records.Count(r => r.OriginalSerialNumber != null);
        merged.MissingUuidCount = definitions.MissingUuidCount;
        if (SerialNumberService.Normalize(merged))
            merged.SerialNumberNotice = "整合数据：" + merged.SerialNumberNotice;
        if (priorNotice.Length > 0)
            merged.SerialNumberNotice = priorNotice + (merged.SerialNumberNotice.Length > 0 ? "\n\n" + merged.SerialNumberNotice : "");
        return merged;
    }

    private static CsvParseResult ParseSource(CsvImportSource source, AnalyzerConfig config, TarImportBatch tarBatch, int[]? positions)
    {
        var layout = source.ConfigText.Length > 0 ? ConfigLoader.Parse(source.ConfigText) : config;
        if (source.ConfigText.Length > 0)
        {
            layout.TestMode = config.TestMode; layout.UuidTestNumbers = config.UuidTestNumbers;
            layout.PassHBins = config.PassHBins; layout.PartialPassHBins = config.PartialPassHBins;
            layout.PassSBins = config.PassSBins; layout.PartialPassSBins = config.PartialPassSBins;
            if (source.RegistrationId != null && config.TestMode == TestAnalysisMode.FT && config.UuidTestNumbers.Count > 0)
                RetestIdentityService.IncludeProductTokens(layout, config);
            else { layout.MissingTokens = config.MissingTokens; layout.NotApplicableTokens = config.NotApplicableTokens; }
        }
        var data = DataFileService.ParseSource(source, layout, tarBatch, positions);
        if (source.StepTemperature.Length != 0)
            foreach (var item in data.Items) item.StepTemperature = source.StepTemperature;
        if (source.RegistrationId != null && config.TestMode == TestAnalysisMode.FT)
            data.RetestIdentitySignature = RetestIdentityService.Signature(config);
        if (source.WaferOverride is { Length: > 0 } && data.MultipleDeviceWafers)
            throw new InvalidDataException("含多晶圆的文件不能整体覆盖为一个片号，请在登记中清空晶圆覆盖值。");
        if (source.WaferOverride != null || source.LotOverride != null || source.ShowLotInWafer)
        {
            data.StdfWaferOrigins = StdfWaferMerge.Empty;
            foreach (var record in data.Records)
            {
                if (source.LotOverride != null) record.Lot = source.LotOverride;
                if (source.WaferOverride is { Length: > 0 }) record.WaferId = source.WaferOverride;
                if (source.ShowLotInWafer) record.WaferId = record.Lot + " / " + record.WaferId;
            }
            data.Records = data.Records.ToList(); // Invalidate any previously materialized wafer-name cache.
            data.DeviceRows = BuildDeviceRows(data.Records);
        }
        return data;
    }

    internal static CsvRecord CloneRecord(CsvRecord record) => new(record.GeneratedId, record.GeneratedId == Guid.Empty ? record.Id : null)
    {
        WaferId = record.WaferId, SerialNumber = record.SerialNumber,
        OriginalSerialNumber = record.OriginalSerialNumber,
        IsFtIdentity = record.IsFtIdentity, UseFtSerialIdentity = record.UseFtSerialIdentity,
        RetestUuid = record.RetestUuid, UuidTestNumbers = record.UuidTestNumbers,
        UuidEncoding = record.UuidEncoding,
        PreferCachedUuid = record.PreferCachedUuid,
        X = record.X, Y = record.Y, Site = record.Site, Result = record.Result, SBin = record.SBin, HBin = record.HBin,
        Product = record.Product, Program = record.Program, Lot = record.Lot,
        StdfTestTime = record.StdfTestTime,
        Measurements = record.Measurements
    };

    internal static CsvRecord[] BuildDeviceRows(IReadOnlyList<CsvRecord> records)
    {
        var devices = new Dictionary<ChipIdentity, CsvRecord>(records.Count);
        byte[]? rowBuffer = null;
        try
        {
            foreach (var record in records)
            {
                if (!record.X.HasValue && !record.Y.HasValue &&
                    string.IsNullOrWhiteSpace(record.ChipSerialNumber) &&
                    string.IsNullOrWhiteSpace(record.Site) &&
                    string.IsNullOrWhiteSpace(record.SBin) &&
                    string.IsNullOrWhiteSpace(record.HBin))
                {
                    bool rawBlank = true;
                    var measurements = record.Measurements;
                    if (measurements.IsOnDisk && measurements.Schema is { } schema)
                    {
                        if (measurements.Count > 0)
                        {
                            var rawRow = measurements.ReadRow(ref rowBuffer);
                            for (int col = 0; col < schema.Keys.Length; col++)
                            {
                                if (!measurements.PresentAt(col)) continue;
                                if (rawRow.IsNumeric(col) || !rawRow.RawTextSpan(col).IsWhiteSpace())
                                {
                                    rawBlank = false;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (string key in measurements.Keys)
                        {
                            measurements.TryGetText(key, out var raw);
                            if (!raw.IsWhiteSpace()) { rawBlank = false; break; }
                        }
                    }
                    if (rawBlank) continue;
                }
                devices[DeviceKey(record)] = record;
            }
        }
        finally
        {
            if (rowBuffer != null) ArrayPool<byte>.Shared.Return(rowBuffer);
        }
        return devices.Values.ToArray();
    }

    internal static TestItemData CloneItem(TestItemData item) => new()
    {
        Id = item.Id, Focus = item.Focus, ColumnIndex = item.ColumnIndex, Name = item.Name, DisplayName = item.DisplayName,
        StepTemperature = item.StepTemperature, StepIndex = item.StepIndex, RetestAxis = item.RetestAxis,
        TestNumber = item.TestNumber, Unit = item.Unit, SBin = item.SBin, HBin = item.HBin,
        StdfChannel = item.StdfChannel,
        UnitMergeNumber = item.UnitMergeNumber, UnitMergeSlot = item.UnitMergeSlot, UnitMergeDisplayName = item.UnitMergeDisplayName,
        IsStdfMeasurement = item.IsStdfMeasurement, DisplayFactor = item.DisplayFactor, DisplayUnit = item.DisplayUnit,
        StdfLowLimitDisplay = item.StdfLowLimitDisplay, StdfHighLimitDisplay = item.StdfHighLimitDisplay,
        LowLimit = item.LowLimit, HighLimit = item.HighLimit,
        NonNumericLowLimitText = item.NonNumericLowLimitText, NonNumericHighLimitText = item.NonNumericHighLimitText
    };
}
