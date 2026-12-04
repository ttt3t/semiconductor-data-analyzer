using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static class SourceCommands
{
    internal static object Inspect(CommandOptions options)
    {
        options.Allow("file", "member");
        string path = InputPath(options.Required("file"));
        string? member = options.One("member");
        var token = AnalysisOperation.Token;
        if (ImportContainerService.IsArchive(path) && member == null)
            return new { path, members = ImportContainerService.Entries(path, token).Select(entry => entry.ArchiveEntry) };
        if (member != null) _ = ArchiveMember(path, member);
        string sourceName = member ?? path;
        if (ImportContainerService.IsSpreadsheet(sourceName))
            return new { path, member, worksheets = SpreadsheetImportService.Worksheets(new(path, ArchiveEntry: member), token)
                .Select(sheet => new { sheet.Name, sheet.Hidden }) };
        if (ImportContainerService.IsStdfName(sourceName) || member == null && DataFileService.IsStdf(path))
            return new { path, member, metadata = ImportContainerService.ReadStdfMetadata(path, member, token) };
        if (!ImportContainerService.IsSupportedEntry(sourceName))
            throw new InvalidDataException($"不支持的数据文件：{sourceName}");
        return new { path, member, requiresLayout = DataFileService.NeedsLayout(new(path, ArchiveEntry: member)) };
    }

    internal static CsvImportSource[] ReadSources(CommandOptions options)
    {
        string[] files = options.Many("file").Select(InputPath).ToArray();
        if (files.Length == 0) throw new CommandUsageException("请至少填写一个 --file。");
        var members = options.Many("member");
        string? sheet = options.One("sheet");
        CsvImportSource[] sources;
        if (members.Length > 0)
        {
            if (files.Length != 1 || !ImportContainerService.IsArchive(files[0]))
                throw new CommandUsageException("--member 需要一个 ZIP 或 TAR --file，可重复填写内部路径。");
            var entries = ImportContainerService.Entries(files[0], AnalysisOperation.Token)
                .ToDictionary(entry => entry.ArchiveEntry!, StringComparer.Ordinal);
            sources = members.Select(member => entries.TryGetValue(member, out var entry) ? entry :
                throw new InvalidDataException($"压缩包中找不到可导入的成员：{member}")).ToArray();
        }
        else sources = files.SelectMany(DefaultSources).ToArray();

        if (sheet != null && (sources.Length != 1 ||
            !ImportContainerService.IsSpreadsheet(sources[0].ArchiveEntry ?? sources[0].Path)))
            throw new CommandUsageException("--sheet 需要正好一个 Excel 工作簿或 Excel 压缩包成员。");
        var mode = ReadStdfMode(options.One("stdf-mode"));
        return sources.Select(source =>
        {
            if (ImportContainerService.IsSpreadsheet(source.ArchiveEntry ?? source.Path))
            {
                var worksheets = SpreadsheetImportService.Worksheets(source, AnalysisOperation.Token);
                source = source with { Worksheet = SpreadsheetImportService.SelectWorksheet(worksheets, sheet).Name };
            }
            return source with { StdfMode = mode };
        }).ToArray();
    }

    private static string InputPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException($"文件不存在：{full}");
        return full;
    }

    private static CsvImportSource ArchiveMember(string path, string member)
    {
        if (!ImportContainerService.IsArchive(path)) throw new CommandUsageException("--member 需要 ZIP 或 TAR 文件。");
        return ImportContainerService.Entries(path, AnalysisOperation.Token)
            .SingleOrDefault(entry => entry.ArchiveEntry == member) ??
            throw new InvalidDataException($"压缩包中找不到可导入的成员：{member}");
    }

    private static CsvImportSource[] DefaultSources(string path)
    {
        if (!ImportContainerService.IsArchive(path))
        {
            if (!ImportContainerService.IsSupportedEntry(path) && !DataFileService.IsStdf(path))
                throw new InvalidDataException($"不支持的数据文件：{path}");
            return [new(path)];
        }
        var entries = ImportContainerService.Entries(path, AnalysisOperation.Token);
        if (ImportContainerService.IsZip(path) && entries.Length > 1)
            throw new CommandUsageException("ZIP 有多个可导入成员。先用 inspect 查看，再通过 --member 选择。");
        return entries;
    }

    private static StdfImportMode ReadStdfMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        null => UiPreferencesService.Current.Value.DefaultStdfMode,
        "93k" => StdfImportMode.Advantest93K,
        "standard" => StdfImportMode.Standard,
        _ => throw new CommandUsageException("--stdf-mode 可填写 93k 或 standard。")
    };

    internal static object Analyze(CommandOptions options)
    {
        options.Allow("file", "member", "sheet", "ini", "stdf-mode", "same-wafer", "catalog", "product", "registration",
            "test", "site", "by-site", "wafer", "by-wafer", "retest");
        var selection = ReadAnalysisInput(options);
        var data = DatasetService.LoadSources(selection.Sources, selection.Config);
        var mode = ReadRetest(options.One("retest"), selection.Retest);
        if (selection.Config.PreferGoodRetest && mode != RetestMode.Last)
            throw new CommandUsageException("当前 INI 启用了良品优先，复测口径须使用 last。");

        var tests = options.Many("test");
        foreach (string key in tests)
            if (!data.Items.Any(item => MatchesTest(item, key)))
                throw new InvalidDataException($"找不到测项：{key}");
        var testIds = tests.Length == 0 ? null : data.Items.Where(item => tests.Any(key => MatchesTest(item, key)))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var analysis = DatasetService.SelectRetests(data, mode, selection.Config);
        var items = testIds == null ? analysis.Items : analysis.Items.Where(item => testIds.Contains(item.Id)).ToList();

        string? site = options.One("site"), wafer = options.One("wafer");
        bool bySite = options.Flag("by-site"), byWafer = options.Flag("by-wafer");
        if ((site != null && bySite) || (wafer != null && byWafer))
            throw new CommandUsageException("指定具体 Site 或晶圆时，请省略对应的 --by-site 或 --by-wafer。");
        var sites = SummaryService.CollectSites(data.Items, data.Records);
        var siteGroups = SelectGroup(sites, site, "Site");
        var waferGroups = SelectGroup(data.Wafers, wafer, "晶圆");
        bool combineSites = !bySite && site == null, combineWafers = !byWafer && wafer == null;
        var rows = SummaryService.Build(items, siteGroups, waferGroups, combineSites, combineWafers, selection.Config);
        var warnings = new[] { data.ImportWarning, data.SerialNumberNotice, data.RetestIdentityNotice }
            .Where(warning => !string.IsNullOrWhiteSpace(warning));
        return new
        {
            sources = selection.Sources.Select(source => new { source.Path, member = source.ArchiveEntry, source.Worksheet, source.RegistrationId }),
            retest = mode, records = data.Records.Count, selectedRecords = analysis.Records.Count,
            wafers = waferGroups, sites = siteGroups, warnings,
            summaries = rows.Select(row => new
            {
                row.TestNumber, testItem = row.DisplayName, row.Unit,
                site = combineSites ? null : row.Site, wafer = combineWafers ? null : row.Wafer,
                lsl = row.LslText, usl = row.UslText,
                lowLimit = Finite(row.Data.DisplayLowLimit), highLimit = Finite(row.Data.DisplayHighLimit),
                row.Count, row.Fails, errors = row.Eorr, inSpecPercent = row.Count > 0 ? Finite(row.InSpecPercent) : null,
                mean = row.Count > 0 ? Finite(row.Mean) : null, median = Finite(row.Median),
                sigma = row.Count > 0 ? Finite(row.Sigma) : null, cpk = Finite(row.Cpk)
            })
        };
    }

    private static (CsvImportSource[] Sources, AnalyzerConfig Config, RetestMode Retest) ReadAnalysisInput(CommandOptions options)
    {
        string? productName = options.One("product");
        string[] registrations = options.Many("registration");
        string? ini = options.One("ini");
        if (productName != null || registrations.Length > 0)
        {
            options.Allow("catalog", "product", "registration", "test", "site", "by-site", "wafer", "by-wafer", "retest");
            var store = CatalogCommands.Open(options);
            var product = CatalogCommands.FindProduct(store, productName ?? options.Required("product"));
            if (registrations.Length == 0) throw new CommandUsageException("请通过 --registration 选择已登记文件 ID。");
            foreach (string id in registrations)
                if (!product.Files.Any(file => file.Id == id)) throw new InvalidDataException($"找不到登记：{id}");
            var sources = ManagedAnalysisService.Sources(product, registrations);
            var first = product.Files.Single(file => file.Id == sources[0].RegistrationId);
            return (sources, ProductYieldService.DefaultConfig(product, first), product.RetestMode);
        }

        options.Allow("file", "member", "sheet", "ini", "stdf-mode", "same-wafer", "test", "site", "by-site", "wafer", "by-wafer", "retest");
        var raw = ReadSources(options);
        string? configPath = ini ?? (File.Exists(AppSettings.LastConfigCopyPath) ? AppSettings.LastConfigCopyPath : null);
        if (configPath == null && raw.Any(DataFileService.NeedsLayout))
            throw new CommandUsageException("CSV 或 Excel 需要 --ini，或先在桌面分析器保存解析配置。");
        var config = configPath == null ? new AnalyzerConfig() : ConfigLoader.Load(configPath);
        bool sameWafer = options.Flag("same-wafer");
        var merge = new ImportOptions(sameWafer, "", true, false, AutoMatch: true, AutoWafer: !sameWafer);
        return (raw.Select((source, index) => index == 0 ? source : source with { Options = merge }).ToArray(), config, RetestMode.Last);
    }

    private static RetestMode ReadRetest(string? mode, RetestMode fallback) => mode?.ToLowerInvariant() switch
    {
        null => fallback,
        "all" => RetestMode.All,
        "first" => RetestMode.First,
        "last" => RetestMode.Last,
        "retests" => RetestMode.OnlyRetests,
        _ => throw new CommandUsageException("--retest 可填写 all、first、last 或 retests。")
    };

    private static bool MatchesTest(TestItemData item, string key) => item.TestNumber.Equals(key, StringComparison.OrdinalIgnoreCase) ||
        item.BaseTestNumber.Equals(key, StringComparison.OrdinalIgnoreCase) || item.Name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
        item.DisplayName.Equals(key, StringComparison.OrdinalIgnoreCase);

    private static string[] SelectGroup(IReadOnlyList<string> groups, string? name, string label)
    {
        if (name == null) return groups.ToArray();
        return groups.Contains(name, StringComparer.Ordinal) ? [name] : throw new InvalidDataException($"找不到{label}：{name}");
    }

    private static double? Finite(double? value) => value is double number && double.IsFinite(number) ? number : null;
}
