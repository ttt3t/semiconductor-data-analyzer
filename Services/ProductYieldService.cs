using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static partial class ProductYieldService
{
    internal const int CombinedBinAnalyticsVersion = 3;
    internal const int StageBinAnalyticsVersion = 4;
    private readonly record struct DeviceKey(string Kind, string Lot, string Wafer, DatasetService.ChipIdKind IdKind,
        string? Id, int X = 0, int Y = 0)
    {
        internal bool Known => IdKind != DatasetService.ChipIdKind.Record;

        internal static DeviceKey From(string kind, string lot, string wafer, string fileId, in SsdIdentity row, bool bySerial)
        {
            var idKind = row.IdentityKind(kind, bySerial);
            return idKind switch
            {
                DatasetService.ChipIdKind.Coordinates => new(kind, lot, wafer, idKind, null, row.X!.Value, row.Y!.Value),
                DatasetService.ChipIdKind.Serial => new(kind, lot, wafer, idKind, row.Serial.Trim()),
                DatasetService.ChipIdKind.Uuid => new(kind, lot, wafer, idKind, row.Uuid),
                _ => new(kind, lot, wafer, idKind, $"{fileId}:{row.Row}")
            };
        }
    }
    internal record Observation(bool KnownIdentity, string HBin, string SBin, OriginalDisposition Disposition, DateTime? TestTime);

    public static void Validate(ManagedProduct product)
    {
        if (string.IsNullOrWhiteSpace(product.Name)) throw new InvalidDataException("请填写产品名称。");
        if (product.Flow.Count == 0) throw new InvalidDataException("请至少添加一个测试步骤。");
        if (product.Files.Select(f => f.Id).Distinct().Count() != product.Files.Count) throw new InvalidDataException("登记记录 ID 重复，请修正产品目录。");
        if (product.Flow.Select(s => s.Id).Distinct().Count() != product.Flow.Count ||
            product.Flow.Any(s => s.Kind is not ("CP" or "FT") || string.IsNullOrWhiteSpace(s.Name) || !double.IsFinite(s.Temperature)))
            throw new InvalidDataException("测试步骤名称、CP/FT 类型或温度无效。");
        foreach (var group in product.Flow.GroupBy(s => s.Kind))
            if (!group.Any(s => s.Required)) throw new InvalidDataException($"{group.Key} 至少要有一个必测步骤。");
        _ = RetestIdentityService.ParseTestNumbers(product.UuidTestNumbers);
        if (product.RetestMode is not (RetestMode.First or RetestMode.Last)) throw new InvalidDataException("管理统计仅支持首测或末次整条记录。");
        if (!Enum.IsDefined(product.TestItemMatch)) throw new InvalidDataException("测项合并依据无效，请重新选择自动、测试编号或测试项名称。");
        _ = ConfigLoader.Parse(product.ConfigText);
    }

    public static AnalyzerConfig FileConfig(ManagedProduct product, ManagedDataFile file)
    {
        var original = DefaultConfig(product, file);
        var config = file.ConfigText.Length > 0 ? ConfigLoader.Parse(file.ConfigText, product.Name + "-文件配置.ini") : original;
        config.PassHBins = original.PassHBins; config.PartialPassHBins = original.PartialPassHBins;
        config.PassSBins = original.PassSBins; config.PartialPassSBins = original.PartialPassSBins;
        config.SBinCategories = original.SBinCategories;
        config.SBinDescriptions = original.SBinDescriptions;
        if (file.ConfigText.Length > 0 && original.TestMode == TestAnalysisMode.FT && original.UuidTestNumbers.Count > 0)
            RetestIdentityService.IncludeProductTokens(config, original);
        config.TestMode = original.TestMode;
        config.UuidTestNumbers = original.UuidTestNumbers;
        config.PreferGoodRetest = original.PreferGoodRetest;
        config.GoodRetestIncludePartialPass = original.GoodRetestIncludePartialPass;
        return config;
    }

    internal static AnalyzerConfig DefaultConfig(ManagedProduct product, ManagedDataFile file)
    {
        string kind = file.StageId.StartsWith("COMBINED:") ? file.SpecifiedKind : product.Flow.Single(s => s.Id == file.StageId).Kind;
        var config = ConfigLoader.Parse(product.ConfigText, product.Name + ".ini");
        config.TestMode = kind == "FT" ? TestAnalysisMode.FT : TestAnalysisMode.CP;
        config.UuidTestNumbers = RetestIdentityService.ParseTestNumbers(product.UuidTestNumbers);
        config.PreferGoodRetest = product.PreferGoodRetest;
        config.GoodRetestIncludePartialPass = product.IncludePartialPass;
        return config;
    }

    public static string Signature(ManagedProduct product) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { Schema = SnapshotSchema(product), product.ConfigText, product.Flow, product.UuidTestNumbers, product.RetestMode,
            product.IncludePartialPass, product.PreferGoodRetest, product.Files }))));

    private static int SnapshotSchema(ManagedProduct product)
    {
        if (!string.IsNullOrWhiteSpace(product.UuidTestNumbers)) return 11;
        var ftStages = product.Flow.Where(stage => stage.Kind == "FT").Select(stage => stage.Id).ToHashSet();
        return product.Files.Any(file => !file.UseSpecifiedYield && ftStages.Contains(file.StageId)) ? 10 : 9;
    }

    internal sealed record SourceStatus(bool Current, Dictionary<string, string> FileStatuses);
    private readonly record struct FileStamp(long? Length, DateTime Modified, string? Error)
    {
        public static FileStamp Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new(info.Length, info.LastWriteTimeUtc, null) : new(null, default, "原文件不存在");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return new(null, default, ex.Message); }
        }
    }

    internal static SourceStatus CheckSources(ManagedProduct product, CancellationToken token)
    {
        var snapshot = product.Snapshot;
        bool current = snapshot is { FailedFiles: 0 } && snapshot.DefinitionSignature == Signature(product);
        var priorById = snapshot?.FileStatuses.ToLookup(f => f.FileId, StringComparer.Ordinal);
        var stamps = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        var statuses = new Dictionary<string, string>(product.Files.Count, StringComparer.Ordinal);
        foreach (var entry in product.Files)
        {
            token.ThrowIfCancellationRequested();
            var prior = priorById?[entry.Id].FirstOrDefault();
            if (entry.UseSpecifiedYield)
            {
                statuses[entry.Id] = prior?.Error.Length > 0 ? prior.Error : "指定良率 · " + entry.SpecifiedOrigin;
                continue;
            }
            if (!stamps.TryGetValue(entry.FilePath, out var stamp))
                stamps.Add(entry.FilePath, stamp = FileStamp.Read(entry.FilePath));
            bool matches = stamp.Error == null && prior != null && stamp.Length == prior.Length && stamp.Modified == prior.LastWriteUtc;
            current &= matches;
            statuses[entry.Id] = stamp.Error ?? (prior == null ? "待计算" : prior.Error.Length > 0 ? prior.Error :
                !matches ? "文件已修改，请重算" : prior.Warning.Length > 0 ? "已统计（警告，悬停查看）" : "已统计");
        }
        return new(current, statuses);
    }

    public static bool IsCurrent(ManagedProduct product) => product.Snapshot != null && CheckSources(product, default).Current;

    internal static void ApplyCalculation(ManagedProduct product, ManagementSnapshot attempt)
    {
        // Only reuse aggregates from a complete run with exactly the same registrations and rules.
        var previous = product.Snapshot;
        if (attempt.FailedFiles > 0 && previous != null && previous.DefinitionSignature == attempt.DefinitionSignature &&
            previous.Files.All(file => file.Error.Length == 0))
            previous.FailedAttempt = attempt.Files;
        else
            product.Snapshot = attempt;
    }

    public static ManagementSnapshot Calculate(ManagedProduct product, CancellationToken token = default, IProgress<string>? progress = null)
    {
        if (!token.CanBeCanceled) token = AnalysisOperation.Token;
        using var operation = new AnalysisOperation(token);
        Validate(product);
        var result = new ManagementSnapshot { DefinitionSignature = Signature(product) };
        var devices = new Dictionary<DeviceKey, Dictionary<string, Observation>>();
        var sources = new SourceIndex();
        using var batches = AnalysisOperation.Storage.Enabled ? new SsdBatches(product, locateRows: false) : null;
        for (int i = 0; i < product.Files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var file = product.Files[i];
            progress?.Report($"读取 {i + 1} / {product.Files.Count}：{file.FileName}");
            var state = new ManagedFileResult { FileId = file.Id }; result.Files.Add(state);
            try
            {
                if (file.UseSpecifiedYield) { ValidateSpecified(product, file); continue; }
                var stage = product.Flow.SingleOrDefault(s => s.Id == file.StageId) ?? throw new InvalidDataException("文件的测试步骤已不存在。");
                if (string.IsNullOrWhiteSpace(file.Lot)) throw new InvalidDataException("未指定批次。");
                ReadFile(product, file, stage, state, devices, sources, token, batches);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException)
            { state.Error = ex.Message; }
        }
        token.ThrowIfCancellationRequested();
        var config = ConfigLoader.Parse(product.ConfigText);
        var sbinClassifier = HBinClassifier.ForSBin(config);
        var categories = config.SBinCategories.SelectMany(c => c.Value.Select(bin => (Bin: BinStatisticsService.NormalizeBin(bin), Name: c.Key)))
            .ToDictionary(c => c.Bin, c => c.Name);
        if (batches == null) Accumulate(devices);
        else
        {
            foreach (var part in batches.Read(sources)) Accumulate(part);
            CombinePartitions(result, batches);
        }

        void Accumulate(Dictionary<DeviceKey, Dictionary<string, Observation>> devices)
        {
            var binCodes = new Dictionary<string, RankedBin>(StringComparer.Ordinal);
            foreach (var group in devices.GroupBy(d => (d.Key.Kind, d.Key.Lot, d.Key.Wafer)))
            {
                token.ThrowIfCancellationRequested();
                var stages = product.Flow.Where(s => s.Kind == group.Key.Kind).ToArray();
                AddAnalytics(product, config, sbinClassifier, result, group, sources, token, batches?.Bounds);
                foreach (var stage in stages)
                {
                    var selected = group.Select(d => d.Value.GetValueOrDefault(stage.Id)).OfType<Observation>().ToArray();
                    void AddStage(IEnumerable<Observation> observations, string? period, List<ManagedYieldRow> yields, List<ManagedCategoryCount> counts)
                    {
                        var row = Row(group.Key, stage.Id, stage.Label, false); row.Period = period ?? "";
                        row.SourceFileIds.UnionWith(sources.Find(group.Key, stage.Id, period));
                        var byCategory = new Dictionary<string, int>();
                        int valid = 0;
                        foreach (var observation in observations)
                        {
                            row.Total++;
                            if (!observation.KnownIdentity) row.MissingIdentity++;
                            if (observation.HBin.Length == 0) row.Pending++;
                            else if (observation.Disposition == OriginalDisposition.Pass) row.Pass++;
                            else if (observation.Disposition == OriginalDisposition.PartialPass) row.PartialPass++;
                            if (observation.SBin.Length == 0) continue;
                            valid++;
                            string category = categories.GetValueOrDefault(BinStatisticsService.NormalizeBin(observation.SBin), "未分类");
                            byCategory[category] = byCategory.GetValueOrDefault(category) + 1;
                        }
                        row.Good = row.Pass + (product.IncludePartialPass ? row.PartialPass : 0);
                        row.Failed = row.Total - row.Good - row.Pending;
                        yields.Add(row);
                        foreach (string name in config.SBinCategories.Keys.Concat(byCategory.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
                            counts.Add(new() { Kind = row.Kind, Lot = row.Lot, Wafer = row.Wafer, StageId = stage.Id, Period = period ?? "",
                                Category = name, Count = byCategory.GetValueOrDefault(name), Total = valid });
                    }
                    AddStage(selected, null, result.Yields, result.Categories);
                    foreach (var month in selected.GroupBy(o => sources.Period(o.TestTime)))
                        AddStage(month, month.Key, result.MonthlyYields, result.MonthlyCategories);
                }
                var required = stages.Where(s => s.Required).Select(s => s.Id).ToArray();
                Dictionary<(string Period, string BinType, CombinedBin Bin), int>? combinedBins =
                    required.Length > 1 ? new() : null;
                var combined = Row(group.Key, "COMBINED:" + group.Key.Kind, group.Key.Kind + " 综合", true);
                foreach (var stage in stages) combined.SourceFileIds.UnionWith(sources.Find(group.Key, stage.Id, null));
                var monthly = new Dictionary<string, ManagedYieldRow>();
                var periodSources = new Dictionary<string, HashSet<(string Stage, string Month)>>();
                var tested = new Observation[required.Length];
                foreach (var device in group)
                {
                    token.ThrowIfCancellationRequested();
                    var observations = device.Value;
                    // Match all temperatures first, then assign the selected chip to its latest measured required step.
                    // Missing timestamps stay explicitly unassigned; registration time is never substituted.
                    int count = 0;
                    DateTime latest = DateTime.MinValue;
                    bool dated = true, missingBin = false, failed = false, allPass = true, allGood = true;
                    foreach (string stage in required)
                    {
                        if (!observations.TryGetValue(stage, out var reading)) continue;
                        tested[count++] = reading;
                        if (reading.TestTime is not DateTime date) dated = false;
                        else if (date > latest) latest = date;
                        if (reading.HBin.Length == 0) missingBin = true;
                        else if (!HBinClassifier.IsGood(reading.Disposition, product.IncludePartialPass)) failed = true;
                        allPass &= reading.Disposition == OriginalDisposition.Pass;
                        allGood &= HBinClassifier.IsGood(reading.Disposition, true);
                    }
                    if (count == 0) continue;
                    bool missingStage = count != required.Length;
                    string month = dated ? sources.Period(latest) : "";
                    if (!monthly.TryGetValue(month, out var periodRow))
                    {
                        monthly[month] = periodRow = Row(group.Key, combined.StageId, combined.StageName, true);
                        periodSources[month] = new();
                    }
                    periodRow.Period = month;
                    // A combined month can depend on earlier-temperature files from
                    // other months; registration timestamps alone cannot recover this.
                    bool known = true;
                    var dependencies = periodSources[month];
                    foreach (var observation in observations)
                    {
                        known &= observation.Value.KnownIdentity;
                        var dependency = (Stage: observation.Key, Month: sources.Period(observation.Value.TestTime));
                        if (dependencies.Add(dependency))
                            periodRow.SourceFileIds.UnionWith(sources.Find(group.Key, dependency.Stage, dependency.Month));
                    }
                    bool sufficientIdentity = known || required.Length == 1; // One required step needs no cross-temperature matching.
                    bool complete = sufficientIdentity && !missingStage;
                    if (combinedBins != null)
                    {
                        var readings = tested.AsSpan(0, count);
                        var hbin = (month, "HBIN", CombineBin(readings, complete, false, failed, null, binCodes));
                        combinedBins[hbin] = combinedBins.GetValueOrDefault(hbin) + 1;
                        var sbin = (month, "SBIN", CombineBin(readings, complete, true, failed, sbinClassifier, binCodes));
                        combinedBins[sbin] = combinedBins.GetValueOrDefault(sbin) + 1;
                    }
                    Count(combined);
                    Count(periodRow);
                    void Count(ManagedYieldRow target)
                    {
                        target.Total++;
                        if (missingStage) target.MissingTemperature++;
                        if (!known) target.MissingIdentity++;
                        if (failed) target.Failed++;
                        else if (complete && !missingBin) target.Good++;
                        else target.Pending++;
                        if (!complete || missingBin) return;
                        if (allPass) target.Pass++;
                        else if (allGood) target.PartialPass++;
                    }
                }
                result.Yields.Add(combined);
                result.MonthlyYields.AddRange(monthly.Values);
                if (combinedBins != null)
                    foreach (var (key, count) in combinedBins)
                        result.CombinedBins.Add(new(group.Key.Kind, group.Key.Lot, group.Key.Wafer, key.Period, key.BinType,
                            key.Bin.Code, key.Bin.FailureCode, key.Bin.Disposition, count));
            }
        }

        ApplySpecified(product, result);
        var overridden = result.Yields.Where(r => r.IsCombined && !r.HasDispositionCounts)
            .Select(r => (r.Kind, r.Lot, r.Wafer)).ToHashSet();
        result.CombinedBins.RemoveAll(r => overridden.Contains((r.Kind, r.Lot, r.Wafer)));
        foreach (var file in product.Files.Where(f => !f.UseSpecifiedYield))
        {
            token.ThrowIfCancellationRequested();
            var state = result.Files.Single(s => s.FileId == file.Id);
            if (state.Error.Length > 0) continue;
            var current = new FileInfo(file.FilePath);
            if (!current.Exists || current.Length != state.Length || current.LastWriteTimeUtc != state.LastWriteUtc)
                throw new IOException($"文件“{file.FileName}”在计算期间又发生变化，本次结果未保存，请重新计算。");
        }
        result.AnalyticsVersion = StageBinAnalyticsVersion;
        result.CalculatedUtc = DateTime.UtcNow;
        return result;
    }

    public static void ValidateSpecified(ManagedProduct product, ManagedDataFile file)
    {
        string kind = file.StageId.StartsWith("COMBINED:") ? file.SpecifiedKind : product.Flow.SingleOrDefault(s => s.Id == file.StageId)?.Kind ?? "";
        if (kind is not ("CP" or "FT") || !product.Flow.Any(s => s.Kind == kind)) throw new InvalidDataException("指定良率的测试步骤无效。");
        if (kind != file.SpecifiedKind || file.StageId.StartsWith("COMBINED:") && file.StageId != "COMBINED:" + kind)
            throw new InvalidDataException("指定良率的 CP / FT 类型与步骤不一致。");
        if (string.IsNullOrWhiteSpace(file.Lot) || kind == "CP" && string.IsNullOrWhiteSpace(file.WaferOverride))
            throw new InvalidDataException("指定 CP 良率需要填写批次和晶圆号；FT 至少填写批次。");
        if (file.SpecifiedIncludePartial != product.IncludePartialPass) throw new InvalidDataException("指定良率的 Pass / PartialPass 口径已变化，请核实并重新登记该指定值。");
        if (file.SpecifiedTotal.HasValue != file.SpecifiedGood.HasValue || file.SpecifiedTotal is <= 0 || file.SpecifiedGood is < 0 || file.SpecifiedGood > file.SpecifiedTotal)
            throw new InvalidDataException("总数和良品数需同时填写，且总数 > 0、0 ≤ 良品数 ≤ 总数；也可同时留空只指定百分比。");
        if (!file.SpecifiedTotal.HasValue && (file.SpecifiedPercent is not double value || !double.IsFinite(value) || value < 0 || value > 100))
            throw new InvalidDataException("请填写 0–100 的良率百分比，或同时填写总数与良品数。");
    }

    private static void ApplySpecified(ManagedProduct product, ManagementSnapshot snapshot)
    {
        var valid = product.Files.Where(f => f.UseSpecifiedYield && snapshot.Files.Single(r => r.FileId == f.Id).Error.Length == 0).ToArray();
        var selected = valid.GroupBy(f => (f.Lot, Wafer: f.SpecifiedKind == "FT" ? "" : f.WaferOverride, f.StageId))
            .Select(g => product.RetestMode == RetestMode.First ? g.First() : g.Last()).ToArray();
        foreach (var file in selected)
        {
            string kind = file.SpecifiedKind, wafer = kind == "FT" ? "" : file.WaferOverride;
            bool combined = file.StageId.StartsWith("COMBINED:");
            var row = new ManagedYieldRow
            {
                Kind = kind, Lot = file.Lot, Wafer = wafer, StageId = file.StageId, IsCombined = combined,
                Period = Month(file.TestTime),
                StageName = combined ? kind + " 综合" : product.Flow.Single(s => s.Id == file.StageId).Label,
                Source = combined ? "指定综合良率" : "指定良率", Note = file.SpecifiedOrigin,
                SourceFileIds = new(StringComparer.Ordinal) { file.Id },
                Total = file.SpecifiedTotal ?? 0, Good = file.SpecifiedGood ?? 0,
                Failed = file.SpecifiedTotal.HasValue ? file.SpecifiedTotal.Value - file.SpecifiedGood!.Value : 0,
                HasSampleCount = file.SpecifiedTotal.HasValue, HasDispositionCounts = false,
                SpecifiedYield = file.SpecifiedTotal.HasValue ? 100.0 * file.SpecifiedGood!.Value / file.SpecifiedTotal.Value : file.SpecifiedPercent
            };
            snapshot.Yields.RemoveAll(r => r.Kind == kind && r.Lot == file.Lot && r.Wafer == wafer && r.StageId == file.StageId);
            snapshot.Yields.Add(row);
            snapshot.MonthlyYields.RemoveAll(r => r.Kind == kind && r.Lot == file.Lot && r.Wafer == wafer && r.StageId == file.StageId);
            snapshot.MonthlyYields.Add(ProductCatalogStore.Clone(row));
        }
        foreach (var group in selected.Where(f => !f.StageId.StartsWith("COMBINED:"))
            .GroupBy(f => (Kind: f.SpecifiedKind, f.Lot, Wafer: f.SpecifiedKind == "FT" ? "" : f.WaferOverride)))
        {
            var required = product.Flow.Where(s => s.Kind == group.Key.Kind && s.Required).ToArray();
            if (!group.Any(f => required.Any(s => s.Id == f.StageId))) continue;
            string id = "COMBINED:" + group.Key.Kind;
            if (selected.Any(f => f.StageId == id && f.Lot == group.Key.Lot && (f.SpecifiedKind == "FT" ? "" : f.WaferOverride) == group.Key.Wafer)) continue;
            snapshot.Yields.RemoveAll(r => r.Kind == group.Key.Kind && r.Lot == group.Key.Lot && r.Wafer == group.Key.Wafer && r.IsCombined);
            snapshot.MonthlyYields.RemoveAll(r => r.Kind == group.Key.Kind && r.Lot == group.Key.Lot && r.Wafer == group.Key.Wafer && r.IsCombined);
            if (required.Length == 1 && group.Any(f => f.StageId == required[0].Id))
            {
                var stageRow = snapshot.Yields.Single(r => r.Kind == group.Key.Kind && r.Lot == group.Key.Lot && r.Wafer == group.Key.Wafer && r.StageId == required[0].Id);
                var combined = ProductCatalogStore.Clone(stageRow); combined.StageId = id; combined.StageName = group.Key.Kind + " 综合"; combined.IsCombined = true;
                combined.Note += "；仅一个必测步骤，综合与该步骤相同。"; snapshot.Yields.Add(combined);
                snapshot.MonthlyYields.Add(ProductCatalogStore.Clone(combined));
            }
            else
            {
                var unavailable = new ManagedYieldRow { Kind = group.Key.Kind, Lot = group.Key.Lot, Wafer = group.Key.Wafer,
                StageId = id, StageName = group.Key.Kind + " 综合", IsCombined = true, CanCalculateYield = false, HasSampleCount = false,
                HasDispositionCounts = false, Source = "无法自动综合", Note = "存在指定的阶段良率，缺少逐颗芯片跨温对应关系；可另行登记物理分 Bin 得到的综合良率。" };
                unavailable.SourceFileIds.UnionWith(snapshot.Yields.Where(r => !r.IsCombined && r.Kind == group.Key.Kind &&
                    r.Lot == group.Key.Lot && r.Wafer == group.Key.Wafer).SelectMany(r => r.SourceFileIds));
                snapshot.Yields.Add(unavailable);
                // The true joint population/date is unknown; retain an explicit unknown-time result.
                snapshot.MonthlyYields.Add(ProductCatalogStore.Clone(unavailable));
            }
        }
    }

    public static double? AggregateYield(IEnumerable<ManagedYieldRow> source)
    {
        var rows = source.ToArray();
        if (rows.Length == 0 || rows.Any(r => !r.CanCalculateYield)) return null;
        if (rows.Length == 1) return rows[0].Yield;
        if (rows.Any(r => !r.HasSampleCount)) return null;
        int total = rows.Sum(r => r.Total); return total == 0 ? null : 100.0 * rows.Sum(r => r.Good) / total;
    }

    private static ManagedYieldRow Row((string Kind, string Lot, string Wafer) key, string id, string name, bool combined) => new()
    { Kind = key.Kind, Lot = key.Lot, Wafer = key.Wafer, StageId = id, StageName = name, IsCombined = combined };

    private static string Month(DateTime? time) => time?.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) ?? "";

    internal static bool Blank(CsvRecord record) => !record.X.HasValue && !record.Y.HasValue &&
            string.IsNullOrWhiteSpace(record.ChipSerialNumber) && string.IsNullOrWhiteSpace(record.Site) &&
            string.IsNullOrWhiteSpace(record.HBin) && string.IsNullOrWhiteSpace(record.SBin) && !record.HasNonblankMeasurements;

    private static void RecordObservation(ManagedProduct product, Dictionary<DeviceKey, Dictionary<string, Observation>> devices,
        DeviceKey key, string stageId, Observation observation)
    {
        if (!devices.TryGetValue(key, out var stages)) devices[key] = stages = new(StringComparer.Ordinal);
        if (!stages.TryGetValue(stageId, out var previous) || RetestPreference.Replace(
            HBinClassifier.IsGood(previous.Disposition, product.IncludePartialPass),
            HBinClassifier.IsGood(observation.Disposition, product.IncludePartialPass),
            product.PreferGoodRetest, product.RetestMode)) stages[stageId] = observation;
    }

    private static void ReadFile(ManagedProduct product, ManagedDataFile file, ProductTestStage stage, ManagedFileResult state,
        Dictionary<DeviceKey, Dictionary<string, Observation>> devices, SourceIndex sources, CancellationToken token, SsdBatches? batches, bool locateRows = false)
    {
        using var operation = new AnalysisOperation(token);
        var info = new FileInfo(file.FilePath);
        if (!info.Exists) throw new FileNotFoundException("原文件不存在，请重新定位路径。", file.FilePath);
        long length = info.Length; DateTime modified = info.LastWriteTimeUtc;
        state.Length = length; state.LastWriteUtc = modified;
        var config = FileConfig(product, file);
        if (batches != null)
        {
            batches.Files.Add(SsdIdentity.Prepare(file, stage, config, state));
            return;
        }
        var data = DataFileService.ReadForYield(file.FilePath, config, token, file.StdfMode, file.ArchiveEntry, file.Worksheet);
        state.Warning = data.ImportWarning;
        token.ThrowIfCancellationRequested();
        if (file.WaferOverride.Length > 0 && stage.Kind == "CP" &&
            data.Records.Where(r => !Blank(r)).Select(r => r.WaferId).Distinct().Skip(1).Any())
            throw new InvalidDataException("含多个晶圆的文件不能整体指定为一个晶圆，请清空晶圆覆盖值并配置 Wafer 列。");
        var classifier = new HBinClassifier(config);
        // Prepare a file transaction first: failed/changed files must not contribute a partial population.
        var readings = new List<(DeviceKey Key, Observation Observation)>(data.Records.Count);
        for (int r = 0; r < data.Records.Count; r++)
        {
            if ((r & 1023) == 0) token.ThrowIfCancellationRequested();
            var record = data.Records[r];
            if (Blank(record)) continue;
            string wafer = stage.Kind == "FT" ? "" : file.WaferOverride.Length > 0 ? file.WaferOverride : record.WaferId;
            if (stage.Kind == "CP" && string.IsNullOrWhiteSpace(wafer)) throw new InvalidDataException("CP 数据缺少晶圆名称，请在登记时指定真实晶圆号。");
            var row = SsdIdentity.From(record, r);
            var key = DeviceKey.From(stage.Kind, file.Lot.Trim(), wafer, file.Id, row, record.UseFtSerialIdentity);
            string hbin = row.HBin, sbin = row.SBin;
            DateTime? time = file.UseStdfTestTime && file.TestTime == file.DetectedStdfTestTime
                ? record.StdfTestTime ?? data.StdfMetadata?.TimeForWafer(record.WaferId) ?? file.TestTime : file.TestTime;
            var disposition = classifier.Classify(hbin);
            readings.Add((key, locateRows && key.Known
                ? new TemperatureReading(hbin, sbin, disposition, time, file.Id, r, record.ChipSerialNumber,
                    record.Site, record.WaferId, record.X, record.Y, record.RetestUuid)
                : new Observation(key.Known, hbin, sbin, disposition, time)));
        }
        info.Refresh();
        if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != modified) throw new IOException("文件在计算期间被修改，请重新计算。");
        token.ThrowIfCancellationRequested();
        if (!locateRows) sources.Add(file, stage, readings);
        foreach (var reading in readings)
            RecordObservation(product, devices, reading.Key, stage.Id, reading.Observation);
        state.Length = length; state.LastWriteUtc = modified; state.Records = readings.Count;
        state.MissingIdentity = readings.Count(r => !r.Observation.KnownIdentity);
    }
}
