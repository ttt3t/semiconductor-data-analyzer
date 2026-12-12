using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static partial class CatalogCommands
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
        EnsureUniqueName(store, product);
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
        var statuses = product.Snapshot?.FileStatuses.ToLookup(file => file.FileId, StringComparer.Ordinal);
        return new
        {
            product = DescribeProduct(product),
            files = product.Files.Select(file =>
            {
                var status = statuses?[file.Id].FirstOrDefault();
                return new { registrationId = file.Id, path = file.FilePath, member = file.ArchiveEntry, file.Worksheet,
                    file.StageId, file.Lot, wafer = file.WaferOverride, file.TestTime, file.StdfMode, file.UseSpecifiedYield,
                    hasLayoutOverride = file.ConfigText.Length > 0, file.SpecifiedTotal, file.SpecifiedGood, file.SpecifiedPercent,
                    specifiedOrigin = file.UseSpecifiedYield ? file.SpecifiedOrigin : null, error = status?.Error, warning = status?.Warning };
            })
        };
    }

    internal static object Register(CommandOptions options)
    {
        string? manifest = options.One("sources");
        if (manifest == null)
            options.Allow("catalog", "product", "step", "file", "member", "sheet", "lot", "wafer", "test-time", "ini", "stdf-mode");
        else options.Allow("catalog", "product", "sources");
        var store = Open(options);
        var product = ProductCatalogStore.Clone(FindProduct(store, options.Required("product")));
        (RegistrationSource Input, CsvImportSource[] Sources)[] groups;
        if (manifest == null)
        {
            groups = [(new RegistrationSource("", options.Required("step"), Lot: options.One("lot"), Wafer: options.One("wafer"),
                TestTime: options.One("test-time"), Ini: options.One("ini")), SourceCommands.ReadSources(options))];
        }
        else
        {
            var inputs = options.ReadJson<RegistrationSource[]>("sources");
            if (inputs.Length == 0) throw new CommandUsageException("--sources 至少需要一个来源。");
            string directory = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
            groups = inputs.Select(input =>
            {
                if (input == null || string.IsNullOrWhiteSpace(input.Path) || string.IsNullOrWhiteSpace(input.Step) ||
                    new[] { input.Lot, input.Wafer, input.TestTime, input.Ini, input.Member, input.Sheet, input.StdfMode }
                        .Any(value => value != null && string.IsNullOrWhiteSpace(value)))
                    throw new CommandUsageException("来源清单中的 path、step 和已填写的可选字段不能为空。");
                var sources = SourceCommands.ReadSources([Path.GetFullPath(input.Path, directory)],
                    input.Member == null ? [] : [input.Member], input.Sheet, input.StdfMode);
                return (input with { Ini = input.Ini == null ? null : Path.GetFullPath(input.Ini, directory) }, sources);
            }).ToArray();
        }
        var registered = new List<(ManagedDataFile File, bool Added)>();
        var token = AnalysisOperation.Token;
        DateTime importTime = DateTime.Now;

        foreach (var (input, sources) in groups)
        {
            var step = FindStep(product, input.Step);
            string? lot = input.Lot?.Trim(), wafer = input.Wafer?.Trim();
            var testTime = ManagedFilenameService.ParseTime(input.TestTime);
            string config = input.Ini == null ? "" : ConfigLoader.Load(input.Ini).IniText!;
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
                    throw new CommandUsageException($"文件“{file.FileName}”缺少批次，请填写 --lot 或来源清单的 lot。");
                if (warning.Length > 0 && (file.WaferOverride.Length == 0 || !file.TestTime.HasValue))
                    Console.Error.WriteLine($"{file.FileName}：{warning}");
                file.TestTime ??= importTime;
                registered.Add(ManagedRegistrationService.Register(product, file));
            }
        }

        RefreshAndSave(store, product, registered.Select(entry => entry.File.Id));
        var snapshot = product.Snapshot!;
        return new
        {
            product = DescribeProduct(product), snapshot.CalculatedUtc, snapshot.FailedFiles,
            registrations = registered.Select(entry => new { registrationId = entry.File.Id, path = entry.File.FilePath,
                member = entry.File.ArchiveEntry, entry.File.Worksheet, entry.File.Lot, wafer = entry.File.WaferOverride, entry.Added })
        };
    }

    private sealed record RegistrationSource(string Path, string Step, string? Member = null, string? Sheet = null,
        string? Lot = null, string? Wafer = null, string? TestTime = null, string? Ini = null, string? StdfMode = null);

    internal static object Yield(CommandOptions options)
    {
        options.Allow("catalog", "product", "recalculate");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        if (options.Flag("recalculate"))
        {
            product = ProductCatalogStore.Clone(product);
            ProductYieldService.ApplyCalculation(product, ProductYieldService.Calculate(product, AnalysisOperation.Token));
            Save(store, product);
        }
        var snapshot = product.Snapshot ?? throw new InvalidDataException("该产品还没有良率结果，请先登记数据或使用 --recalculate。");
        return new
        {
            product = DescribeProduct(product), current = ProductYieldService.CheckSources(product, AnalysisOperation.Token).Current,
            snapshot.CalculatedUtc, snapshot.FailedFiles, usingPreviousResult = snapshot.FailedAttempt != null, fileStatuses = snapshot.FileStatuses,
            yields = snapshot.Yields.Select(row => new { row.Kind, row.StageId, row.StageName, row.Lot, row.Wafer, row.IsCombined,
                total = row.HasSampleCount ? (int?)row.Total : null, good = row.HasSampleCount ? (int?)row.Good : null,
                failed = row.HasSampleCount ? (int?)row.Failed : null, row.Pending, row.MissingTemperature, row.MissingIdentity,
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
