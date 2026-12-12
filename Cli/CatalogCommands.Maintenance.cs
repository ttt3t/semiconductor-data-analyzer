using System.Globalization;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static partial class CatalogCommands
{
    internal static object ExportProduct(CommandOptions options)
    {
        options.Allow("catalog", "product", "output", "overwrite");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        string output = Path.GetFullPath(options.Required("output"));
        bool overwrite = options.Flag("overwrite");
        if (!Path.GetExtension(output).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            throw new CommandUsageException("产品配置的输出路径须使用 .ini 扩展名。");
        if (Path.GetFullPath(store.FilePath).Equals(output, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new CommandUsageException("输出不能覆盖产品目录。");
        if (!overwrite && File.Exists(output)) throw new CommandUsageException("输出文件已存在。请使用其他路径或指定 --overwrite。");
        string ini = product.ConfigText.Length == 0 ? ConfigLoader.Serialize(new AnalyzerConfig()) : product.ConfigText;
        AtomicFile.WriteAllText(output, ProductIni.Write(ProductIni.ApplySharedRules(ini, product), product), overwrite: overwrite);
        return new { path = output, product = DescribeProduct(product) };
    }

    internal static object UpdateProduct(CommandOptions options)
    {
        options.Allow("catalog", "product", "name", "ini");
        var store = Open(options);
        var current = FindProduct(store, options.Required("product"));
        string? name = options.One("name")?.Trim(), path = options.One("ini");
        if (name == null && path == null) throw new CommandUsageException("请填写 --name 或 --ini。");

        var product = ProductCatalogStore.Clone(current);
        string ini = path == null ? product.ConfigText : ConfigLoader.Load(path).IniText!;
        if (path != null) ProductIni.TryRead(ini, product);
        product.Name = name ?? product.Name.Trim();
        if (product.PreferGoodRetest) product.RetestMode = RetestMode.Last;
        EnsureUniqueName(store, product);
        product.ConfigText = ProductIni.Write(ProductIni.ApplySharedRules(ini, product), product);
        ProductYieldService.Validate(product);
        if (product.Files.Any(file => file.StageId.StartsWith("COMBINED:", StringComparison.Ordinal)
            ? !product.Flow.Any(step => step.Kind == file.SpecifiedKind)
            : !product.Flow.Any(step => step.Id == file.StageId)))
            throw new InvalidDataException("更新后的 Testflow 缺少仍有登记的步骤。请保留原步骤 ID，或先迁移／移除相关登记。");

        if (product.Files.Count == 0) Save(store, product);
        else
        {
            var previouslyReadable = current.Snapshot?.Files.Where(status => status.Error.Length == 0)
                .Select(status => status.FileId).ToHashSet(StringComparer.Ordinal);
            RefreshAndSave(store, product, product.Files.Where(file => path != null && !file.UseSpecifiedYield &&
                (previouslyReadable == null || previouslyReadable.Contains(file.Id))).Select(file => file.Id));
        }
        return new { product = DescribeProduct(product), failedFiles = product.Snapshot?.FailedFiles ?? 0 };
    }

    internal static object DeleteProduct(CommandOptions options)
    {
        options.Allow("catalog", "product", "confirm");
        if (!options.Flag("confirm")) throw new CommandUsageException("删除产品需要 --confirm。");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        AnalysisOperation.CheckCancellation();
        store.DeleteProduct(product.Id);
        return new { productId = product.Id, removedRegistrations = product.Files.Count };
    }

    internal static object EditRegistration(CommandOptions options)
    {
        options.Allow("catalog", "product", "registration", "file", "member", "sheet", "step", "lot", "wafer", "clear-wafer",
            "test-time", "ini", "default-ini", "stdf-mode");
        var store = Open(options);
        var product = ProductCatalogStore.Clone(FindProduct(store, options.Required("product")));
        var file = FindRegistration(product, options.Required("registration"));
        string? path = options.One("file"), member = options.One("member"), sheet = options.One("sheet");
        string? step = options.One("step"), lot = options.One("lot")?.Trim(), wafer = options.One("wafer")?.Trim();
        string? ini = options.One("ini"), stdfMode = options.One("stdf-mode");
        var time = ManagedFilenameService.ParseTime(options.One("test-time"));
        bool clearWafer = options.Flag("clear-wafer"), defaultIni = options.Flag("default-ini");
        if (wafer != null && clearWafer || ini != null && defaultIni)
            throw new CommandUsageException("--wafer 与 --clear-wafer、--ini 与 --default-ini 分别二选一。");
        if (path == null && member == null && sheet == null && step == null && lot == null && wafer == null && ini == null &&
            stdfMode == null && time == null && !clearWafer && !defaultIni)
            throw new CommandUsageException("请至少指定一项要修改的登记字段。");

        if (file.UseSpecifiedYield)
        {
            if (path != null || member != null || sheet != null || ini != null || defaultIni || stdfMode != null || step != null)
                throw new CommandUsageException("指定良率使用 set-yield 修改步骤或数值。源文件选项用于普通登记。");
        }
        else
        {
            if (path != null || member != null || sheet != null)
            {
                string newPath = path ?? file.FilePath;
                string? newMember = member ?? (ImportContainerService.IsArchive(newPath) ? file.ArchiveEntry : null);
                string? newSheet = sheet ?? (ImportContainerService.IsSpreadsheet(newMember ?? newPath) ? file.Worksheet : null);
                var sources = SourceCommands.ReadSources([newPath], newMember == null ? [] : [newMember], newSheet, stdfMode);
                if (sources.Length != 1)
                    throw new CommandUsageException("修改一条登记时须明确选择一个源文件或压缩包成员。");
                var source = sources[0];
                file.FilePath = source.Path;
                file.ArchiveEntry = source.ArchiveEntry;
                file.Worksheet = source.Worksheet;
                if (stdfMode != null) file.StdfMode = source.StdfMode;
                if (!ImportContainerService.IsStdfName(source.ArchiveEntry ?? source.Path) &&
                    (source.ArchiveEntry != null || !DataFileService.IsStdf(source.Path)))
                {
                    file.UseStdfTestTime = false;
                    file.DetectedStdfTestTime = null;
                }
            }
            else if (stdfMode != null) file.StdfMode = SourceCommands.ReadStdfMode(stdfMode);
            if (step != null) file.StageId = FindStep(product, step).Id;
            if (ini != null) file.ConfigText = ConfigLoader.Load(ini).IniText!;
            if (defaultIni) file.ConfigText = "";
        }

        if (lot != null) file.Lot = lot;
        if (clearWafer || wafer != null) file.WaferOverride = wafer ?? "";
        if (time.HasValue)
        {
            file.TestTime = time;
            file.UseStdfTestTime = false;
        }
        if (!file.UseSpecifiedYield && product.Files.Any(other => other.Id != file.Id && ManagedRegistrationService.SameSource(other, file)))
            throw new InvalidDataException("该来源已登记在同一批次、晶圆与步骤，请使用现有登记 ID。");
        RefreshAndSave(store, product, [file.Id]);
        return new { registrationId = file.Id, path = file.FilePath, member = file.ArchiveEntry, file.Worksheet, file.StageId,
            file.Lot, wafer = file.WaferOverride, file.TestTime, product.Snapshot!.FailedFiles };
    }

    internal static object RemoveRegistration(CommandOptions options)
    {
        options.Allow("catalog", "product", "registration", "confirm");
        if (!options.Flag("confirm")) throw new CommandUsageException("移除登记需要 --confirm。");
        var store = Open(options);
        var product = ProductCatalogStore.Clone(FindProduct(store, options.Required("product")));
        var ids = options.Many("registration").ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) throw new CommandUsageException("请填写至少一个 --registration ID。");
        foreach (string id in ids) _ = FindRegistration(product, id);
        product.Files.RemoveAll(file => ids.Contains(file.Id));
        RefreshAndSave(store, product, []);
        return new { productId = product.Id, removedRegistrations = ids.Count, product.Snapshot!.FailedFiles };
    }

    internal static object SetYield(CommandOptions options)
    {
        options.Allow("catalog", "product", "registration", "step", "combined", "lot", "wafer", "test-time", "origin", "total", "good", "percent");
        var store = Open(options);
        var product = ProductCatalogStore.Clone(FindProduct(store, options.Required("product")));
        string? id = options.One("registration"), step = options.One("step"), combined = options.One("combined")?.ToUpperInvariant();
        if (step != null && combined != null || combined != null && combined is not ("CP" or "FT"))
            throw new CommandUsageException("请填写 --step 或 --combined CP|FT，二选一。");
        var file = id == null ? new ManagedDataFile() : FindRegistration(product, id);
        if (combined != null)
        {
            if (!product.Flow.Any(stage => stage.Kind == combined)) throw new InvalidDataException($"产品没有 {combined} 测试步骤。");
            file.StageId = "COMBINED:" + combined;
            file.SpecifiedKind = combined;
        }
        else if (step != null || !file.StageId.StartsWith("COMBINED:", StringComparison.Ordinal))
        {
            if (step == null && id == null) throw new CommandUsageException("新登记需要 --step 或 --combined。");
            var stage = FindStep(product, step ?? file.StageId);
            file.StageId = stage.Id;
            file.SpecifiedKind = stage.Kind;
        }

        string? total = options.One("total"), good = options.One("good"), percent = options.One("percent");
        file.SpecifiedTotal = file.SpecifiedGood = null;
        file.SpecifiedPercent = null;
        if (percent != null && total == null && good == null &&
            double.TryParse(percent, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            file.SpecifiedPercent = value;
        else if (percent == null && int.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out int count) &&
            int.TryParse(good, NumberStyles.None, CultureInfo.InvariantCulture, out int passed))
        {
            file.SpecifiedTotal = count;
            file.SpecifiedGood = passed;
        }
        else throw new CommandUsageException("请填写 --total 和 --good，或者只填写 --percent。");
        file.UseSpecifiedYield = true;
        file.SpecifiedIncludePartial = product.IncludePartialPass;
        file.SpecifiedOrigin = options.One("origin")?.Trim() ?? file.SpecifiedOrigin;
        file.Lot = options.One("lot")?.Trim() ?? file.Lot;
        file.WaferOverride = options.One("wafer")?.Trim() ?? file.WaferOverride;
        var time = ManagedFilenameService.ParseTime(options.One("test-time"));
        file.TestTime = time ?? file.TestTime ?? DateTime.Now;
        if (time.HasValue) file.UseStdfTestTime = false;
        ProductYieldService.ValidateSpecified(product, file);

        if (id == null) product.Files.Add(file);
        RefreshAndSave(store, product, [file.Id]);
        return new { registrationId = file.Id, file.StageId, file.Lot, wafer = file.WaferOverride,
            file.SpecifiedTotal, file.SpecifiedGood, file.SpecifiedPercent, file.SpecifiedOrigin, product.Snapshot!.FailedFiles };
    }

    private static ProductTestStage FindStep(ManagedProduct product, string value) =>
        Choose(product.Flow, value.Trim(), stage => stage.Id, stage => stage.Name, "测试步骤");

    private static ManagedDataFile FindRegistration(ManagedProduct product, string id) =>
        product.Files.SingleOrDefault(file => file.Id == id) ?? throw new InvalidDataException($"找不到登记：{id}");

    private static void EnsureUniqueName(ProductCatalogStore store, ManagedProduct product)
    {
        if (store.Catalog.Products.Any(existing => existing.Id != product.Id && existing.Name.Equals(product.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"产品已存在：{product.Name}");
    }

    private static void RefreshAndSave(ProductCatalogStore store, ManagedProduct product, IEnumerable<string> requiredRegistrations)
    {
        var token = AnalysisOperation.Token;
        bool current = ProductYieldService.CheckSources(product, token).Current;
        if (!current) ProductYieldService.ApplyCalculation(product, ProductYieldService.Calculate(product, token));
        var required = requiredRegistrations.ToHashSet(StringComparer.Ordinal);
        var errors = product.Snapshot!.FileStatuses.Where(file => required.Contains(file.FileId) && file.Error.Length > 0)
            .Select(file => $"{FindRegistration(product, file.FileId).FileName}：{file.Error}").ToArray();
        if (errors.Length > 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        if (!current) Save(store, product);
    }
}
