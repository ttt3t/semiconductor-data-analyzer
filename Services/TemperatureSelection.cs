using System.IO;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal sealed record TemperatureReading(string HBin, string SBin, OriginalDisposition Disposition, DateTime? TestTime,
    string FileId, int Row, string Serial, string Site, string Wafer, int? X, int? Y, string? Uuid)
    : ProductYieldService.Observation(true, HBin, SBin, Disposition, TestTime);

internal sealed record TemperatureChip(string Lot, string Wafer, TemperatureReading?[] Readings);
internal sealed record TemperatureGroup(string Pattern, IReadOnlyCollection<TemperatureChip> Chips)
{
    public int Count => Chips.Count;
    internal IEnumerable<string> Wafers => Chips is SsdChips disk ? disk.Wafers : Chips.Select(c => c.Wafer);
    internal TemperatureGroup ForWafer(string wafer) =>
        new(Pattern, Chips is SsdChips disk ? disk.ForWafer(wafer) : Chips.Where(c => c.Wafer == wafer).ToList());
    public string[] States => Pattern.Select(c => c switch { 'P' => "Pass", 'F' => "Fail", 'M' => "未测", _ => "无 HBIN" }).ToArray();
}

public static partial class ProductYieldService
{
    internal static TemperatureSelection ScanTemperatures(ManagedProduct product, string kind, string? lot = null,
        string? wafer = null, IProgress<string>? progress = null)
    {
        using var operation = new AnalysisOperation(AnalysisOperation.Token);
        Validate(product);
        var steps = product.Flow.Where(s => s.Kind == kind).ToArray();
        if (steps.Length < 2) throw new InvalidDataException("所选 CP 或 FT 至少需要两个测试步骤。");
        if (kind == "FT" && wafer != null) throw new InvalidDataException("FT 按批次匹配，请省略晶圆筛选。");
        var byId = steps.ToDictionary(s => s.Id);
        var devices = new Dictionary<DeviceKey, Dictionary<string, Observation>>();
        var sources = new SourceIndex();
        using var batches = AnalysisOperation.Storage.Enabled ? new SsdBatches(product, locateRows: true) : null;
        var warnings = new List<string>();
        var files = new Dictionary<ManagedDataFile, ManagedFileResult>();
        foreach (var file in product.Files)
        {
            AnalysisOperation.CheckCancellation();
            if (!byId.TryGetValue(file.StageId, out var step) || lot != null && lot != file.Lot.Trim() ||
                wafer != null && file.WaferOverride.Length > 0 && wafer != file.WaferOverride) continue;
            if (file.UseSpecifiedYield)
            {
                warnings.Add($"{file.Lot} {step.Label}：指定良率无逐颗判定，已跳过该登记。");
                continue;
            }
            if (string.IsNullOrWhiteSpace(file.Lot)) throw new InvalidDataException($"文件 {file.FileName} 缺少登记批次。");
            progress?.Report($"扫描 {step.Label} · {file.FileName}");
            var state = new ManagedFileResult { FileId = file.Id };
            ReadFile(product, file, step, state, devices, sources, AnalysisOperation.Token, batches, locateRows: true);
            files.Add(file, state);
            if (state.Warning.Length > 0) warnings.Add(file.FileName + "：" + state.Warning);
        }
        if (files.Count == 0) throw new InvalidDataException("所选范围无逐颗登记文件，指定良率不能用于跨温匹配。");
        int missing = 0;
        var groups = new Dictionary<string, TemperatureGroup>();
        var codes = new char[steps.Length];
        var fileIds = batches?.Files.Select(f => f.File.Id).ToArray();
        var fileNumbers = fileIds?.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var diskReadings = batches == null ? null : new TemperatureReading?[steps.Length];
        BinaryWriter? output = batches == null ? null : new(AnalysisOperation.Storage.Temporary("chips"));
        try
        {
            if (batches == null) Collect(devices);
            else
            {
                foreach (var part in batches.Read(sources)) Collect(part);
                output!.Flush();
                foreach (var group in groups.Values) ((SsdChips)group.Chips).Finish();
            }
        }
        catch { output?.Dispose(); throw; }

        void Collect(Dictionary<DeviceKey, Dictionary<string, Observation>> part)
        {
            foreach (var (key, observations) in part)
            {
                AnalysisOperation.CheckCancellation();
                if (wafer != null && key.Wafer != wafer) continue;
                if (!observations.Values.First().KnownIdentity) { missing++; continue; }
                var readings = diskReadings ?? new TemperatureReading?[steps.Length];
                for (int i = 0; i < steps.Length; i++)
                {
                    var reading = (TemperatureReading?)observations.GetValueOrDefault(steps[i].Id);
                    readings[i] = reading;
                    codes[i] = reading == null ? 'M' : reading.HBin.Length == 0 ? 'U' :
                        HBinClassifier.IsGood(reading.Disposition, product.IncludePartialPass) ? 'P' : 'F';
                }
                string pattern = new(codes);
                if (!groups.TryGetValue(pattern, out var group)) groups[pattern] = group = new(pattern,
                        output == null ? new List<TemperatureChip>() : new SsdChips(output, steps.Length, fileIds!));
                // The FT wafer is informational only. It must never split a cross-wafer UUID.
                string label = kind == "CP" ? key.Wafer : readings.First(r => r != null)!.Wafer;
                if (group.Chips is SsdChips saved) saved.Add(key.Lot, label, readings, batches!.Order[key], batches.Partition, fileNumbers!);
                else ((List<TemperatureChip>)group.Chips).Add(new(key.Lot, label, readings));
            }
        }
        if (missing > 0) warnings.Add($"{missing} 条记录缺少跨温身份，已排除。");
        return new(product, steps, groups.Values.OrderByDescending(g => g.Count).ThenBy(g => g.Pattern, StringComparer.Ordinal).ToArray(),
            files, missing, warnings, output);
    }
}

internal sealed partial class TemperatureSelection(ManagedProduct product, ProductTestStage[] steps, TemperatureGroup[] groups,
    Dictionary<ManagedDataFile, ManagedFileResult> files, int missingIdentity, List<string> warnings, BinaryWriter? output = null) : IDisposable
{
    public void Dispose() => output?.Dispose();
    public ProductTestStage[] Steps { get; } = steps;
    public TemperatureGroup[] Groups { get; } = groups;
    public int MissingIdentity { get; } = missingIdentity;
    public IReadOnlyList<string> Warnings { get; } = warnings;

    private void CheckFiles()
    {
        foreach (var (file, stamp) in files)
        {
            var info = new FileInfo(file.FilePath);
            if (!info.Exists || info.Length != stamp.Length || info.LastWriteTimeUtc != stamp.LastWriteUtc)
                throw new InvalidDataException($"原文件已变化，请重新扫描：{file.FileName}");
        }
    }

    internal (CsvParseResult Data, AnalyzerConfig Config) LoadAnalysis(TemperatureGroup[] selected, int[] stepIndices)
    {
        bool multipleLots = stepIndices.Length > 1 && files.Keys.Select(file => file.Lot.Trim()).Distinct().Skip(1).Any();
        var parts = stepIndices.Select((step, index) =>
        {
            using var progress = ImportProgress.Stage((double)index / stepIndices.Length, (index + 1.0) / stepIndices.Length, Steps[step].Label);
            var (data, config, _) = LoadStage(selected, step, multipleLots);
            foreach (var item in data.Items) item.StepIndex = index;
            return (data, config);
        }).ToArray();
        if (parts.Length == 1) return parts[0];
        return (TemperatureComparison.Combine(parts.Select(p => p.data).ToArray()), parts[0].config);
    }

    internal (CsvParseResult Data, AnalyzerConfig Config, string[] Patterns) LoadStage(TemperatureGroup[] selected, int step,
        bool showLotInWafer = false)
    {
        CheckFiles();
        var rows = new Dictionary<string, List<(int Row, string Pattern)>>();
        foreach (var group in selected)
        {
            if (group.Pattern[step] == 'M') continue;
            var locations = group.Chips is ITemperaturePositions disk ? disk.Positions(step) :
                group.Chips.Select(c => c.Readings[step]).OfType<TemperatureReading>().Select(r => (r.FileId, r.Row));
            foreach (var (fileId, row) in locations)
            {
                AnalysisOperation.CheckCancellation();
                if (!rows.TryGetValue(fileId, out var list)) rows.Add(fileId, list = new());
                list.Add((row, group.Pattern));
            }
        }
        if (rows.Count == 0) throw new InvalidDataException($"所选芯片在 {Steps[step].Label} 均未测，无法提取该步骤数据。");
        var sources = ManagedAnalysisService.Sources(product, rows.Keys);
        // A LOT can be absent at one step. Its absence must not change the other wafers' identities.
        if (showLotInWafer)
            for (int i = 0; i < sources.Length; i++) sources[i] = sources[i] with { ShowLotInWafer = true };
        var config = ProductYieldService.DefaultConfig(product, files.Keys.First(f => f.Id == sources[0].RegistrationId));
        var positions = new Dictionary<string, int[]>();
        var patterns = new List<string>();
        foreach (var source in sources)
        {
            var ordered = rows[source.RegistrationId!];
            ordered.Sort((a, b) => a.Row.CompareTo(b.Row));
            positions.Add(source.RegistrationId!, ordered.Select(p => p.Row).ToArray());
            patterns.AddRange(ordered.Select(p => p.Pattern));
        }
        var data = DatasetService.ReadSources(null, sources, config, positions);
        CheckFiles();
        return (data, config, patterns.ToArray());
    }
}
