using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static class CatalogCommands
{
    internal static ProductCatalogStore Open(CommandOptions options) => new(options.One("catalog"));

    internal static ManagedProduct FindProduct(ProductCatalogStore store, string value) => Choose(
        store.Catalog.Products, value, product => product.Id, product => product.Name, "产品");

    internal static object Products(CommandOptions options)
    {
        options.Allow("catalog");
        var store = Open(options);
        return new { catalog = store.FilePath, products = store.Catalog.Products.Select(DescribeProduct) };
    }

    internal static object Create(CommandOptions options)
    {
        options.Allow("catalog", "name", "ini", "kind");
        var store = Open(options);
        string? path = options.One("ini");
        var config = path == null ? new AnalyzerConfig() : ConfigLoader.Load(path);
        string ini = config.IniText ?? ConfigLoader.Serialize(config);
        var product = new ManagedProduct();
        string? kind = options.One("kind")?.ToUpperInvariant();
        if (kind != null && kind is not ("CP" or "FT")) throw new CommandUsageException("--kind 可填写 CP 或 FT。");
        if (ProductIni.TryRead(ini, product))
        {
            if (kind != null) throw new CommandUsageException("产品 INI 已包含测试流程，请省略 --kind。");
        }
        else
        {
            product.Flow.Add(new() { Kind = kind ?? config.TestMode.ToString() });
            product.UuidTestNumbers = string.Join(",", config.UuidTestNumbers);
            product.PreferGoodRetest = config.PreferGoodRetest;
            product.IncludePartialPass = config.GoodRetestIncludePartialPass;
        }

        product.Name = options.One("name")?.Trim() ?? product.Name.Trim();
        if (product.Name.Length == 0) throw new CommandUsageException("请填写 --name，或加载含产品名称的 INI。");
        if (store.Catalog.Products.Any(existing => existing.Name.Equals(product.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"产品已存在：{product.Name}");
        product.ConfigText = ProductIni.Write(ProductIni.ApplySharedRules(ini, product), product);
        ProductYieldService.Validate(product);
        Save(store, product);
        return DescribeProduct(product);
    }

    internal static object Files(CommandOptions options)
    {
        options.Allow("catalog", "product");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        var statuses = product.Snapshot?.Files.ToLookup(file => file.FileId, StringComparer.Ordinal);
        return new
        {
            product = DescribeProduct(product),
            files = product.Files.Select(file =>
            {
                var status = statuses?[file.Id].FirstOrDefault();
                return new { registrationId = file.Id, path = file.FilePath, member = file.ArchiveEntry, file.Worksheet,
                    file.StageId, file.Lot, wafer = file.WaferOverride, file.TestTime, file.StdfMode, file.UseSpecifiedYield,
                    error = status?.Error, warning = status?.Warning };
            })
        };
    }

    internal static object Register(CommandOptions options)
    {
        options.Allow("catalog", "product", "step", "file", "member", "sheet", "lot", "wafer", "test-time", "ini", "stdf-mode");
        var store = Open(options);
        var product = ProductCatalogStore.Clone(FindProduct(store, options.Required("product")));
        var step = Choose(product.Flow, options.Required("step"), stage => stage.Id, stage => stage.Name, "测试步骤");
        var sources = SourceCommands.ReadSources(options);
        string? ini = options.One("ini"), lot = options.One("lot")?.Trim(), wafer = options.One("wafer")?.Trim();
        string? timeText = options.One("test-time");
        var testTime = ManagedFilenameService.ParseTime(timeText);
        if (timeText != null && testTime == null) throw new CommandUsageException("--test-time 请填写有效日期或 yyyy-MM-dd HH:mm:ss。");
        string config = ini == null ? "" : ConfigLoader.Load(ini).IniText!;
        var registered = new List<(ManagedDataFile File, bool Added)>();
        var token = AnalysisOperation.Token;
        DateTime importTime = DateTime.Now;

        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var file = new ManagedDataFile
            {
                FilePath = source.Path, ArchiveEntry = source.ArchiveEntry, Worksheet = source.Worksheet,
                StageId = step.Id, StdfMode = source.StdfMode, ConfigText = config,
                Lot = lot ?? "", WaferOverride = wafer ?? "", TestTime = testTime
            };
            string warning = ManagedFilenameService.Apply(file, product.FilenameRule);
            if (ImportContainerService.IsStdfName(source.ArchiveEntry ?? source.Path) ||
                source.ArchiveEntry == null && DataFileService.IsStdf(source.Path))
                ManagedRegistrationService.ApplyStdfMetadata(file,
                    ImportContainerService.ReadStdfMetadata(file.FilePath, file.ArchiveEntry, token),
                    useLot: lot == null, useWafer: wafer == null, useTime: testTime == null);
            if (file.Lot.Length == 0)
                throw new CommandUsageException($"文件“{file.FileName}”缺少批次，请填写 --lot。");
            if (warning.Length > 0 && (file.WaferOverride.Length == 0 || !file.TestTime.HasValue))
                Console.Error.WriteLine($"{file.FileName}：{warning}");
            file.TestTime ??= importTime;
            registered.Add(ManagedRegistrationService.Register(product, file));
        }

        var checkedSources = ProductYieldService.CheckSources(product, token);
        if (!checkedSources.Current)
            product.Snapshot = ProductYieldService.Calculate(product, token);
        var snapshot = product.Snapshot!;
        var requested = registered.Select(entry => entry.File.Id).ToHashSet(StringComparer.Ordinal);
        var errors = snapshot.Files.Where(file => requested.Contains(file.FileId) && file.Error.Length > 0)
            .Select(file => $"{product.Files.Single(source => source.Id == file.FileId).FileName}：{file.Error}").ToArray();
        if (errors.Length > 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        if (!checkedSources.Current) Save(store, product);
        return new
        {
            product = DescribeProduct(product), snapshot.CalculatedUtc, snapshot.FailedFiles,
            registrations = registered.Select(entry => new { registrationId = entry.File.Id, path = entry.File.FilePath,
                member = entry.File.ArchiveEntry, entry.File.Worksheet, entry.File.Lot, wafer = entry.File.WaferOverride, entry.Added })
        };
    }

    internal static object Yield(CommandOptions options)
    {
        options.Allow("catalog", "product", "recalculate");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        if (options.Flag("recalculate"))
        {
            product = ProductCatalogStore.Clone(product);
            product.Snapshot = ProductYieldService.Calculate(product, AnalysisOperation.Token);
            Save(store, product);
        }
        var snapshot = product.Snapshot ?? throw new InvalidDataException("该产品还没有良率结果，请先登记数据或使用 --recalculate。");
        return new
        {
            product = DescribeProduct(product), current = ProductYieldService.CheckSources(product, AnalysisOperation.Token).Current,
            snapshot.CalculatedUtc, snapshot.FailedFiles, fileStatuses = snapshot.Files,
            yields = snapshot.Yields.Select(row => new { row.Kind, row.StageId, row.StageName, row.Lot, row.Wafer, row.IsCombined,
                total = row.HasSampleCount ? (int?)row.Total : null, good = row.HasDispositionCounts ? (int?)row.Good : null,
                failed = row.HasDispositionCounts ? (int?)row.Failed : null, row.Pending, row.MissingTemperature, row.MissingIdentity,
                yieldPercent = row.Yield, row.Source, row.Note })
        };
    }

    private static object DescribeProduct(ManagedProduct product) => new
    {
        product.Id, product.Name, fileCount = product.Files.Count,
        steps = product.Flow.Select(step => new { step.Id, step.Name, step.Kind, step.Temperature, step.Required })
    };

    private static T Choose<T>(IReadOnlyList<T> items, string value, Func<T, string> id, Func<T, string> name, string label) where T : class
    {
        var exact = items.FirstOrDefault(item => id(item) == value);
        if (exact != null) return exact;
        var matches = items.Where(item => name(item).Equals(value, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidDataException($"找不到{label}：{value}"),
            _ => throw new InvalidDataException($"{label}名称不唯一，请使用 ID：{value}")
        };
    }

    private static void Save(ProductCatalogStore store, ManagedProduct product)
    {
        AnalysisOperation.CheckCancellation();
        var catalog = ProductCatalogStore.Clone(store.Catalog);
        int index = catalog.Products.FindIndex(existing => existing.Id == product.Id);
        if (index < 0) catalog.Products.Add(product);
        else catalog.Products[index] = product;
        store.Save(catalog);
    }
}
