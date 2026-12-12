using System.Globalization;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static partial class SourceCommands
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
        => ReadSources(options.Many("file"), options.Many("member"), options.One("sheet"), options.One("stdf-mode"));

    internal static CsvImportSource[] ReadSources(string[] paths, string[] members, string? sheet, string? stdfMode)
    {
        string[] files = paths.Select(InputPath).ToArray();
        if (files.Length == 0) throw new CommandUsageException("请至少填写一个 --file。");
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
        var mode = ReadStdfMode(stdfMode);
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

    internal static string InputPath(string path)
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

    internal static StdfImportMode ReadStdfMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        null => UiPreferencesService.Current.Value.DefaultStdfMode,
        "93k" => StdfImportMode.Advantest93K,
        "standard" => StdfImportMode.Standard,
        _ => throw new CommandUsageException("--stdf-mode 可填写 93k 或 standard。")
    };

    internal static object Analyze(CommandOptions options)
    {
        var selection = ReadAnalysisInput(options, "by-site", "by-wafer");
        var original = DatasetService.LoadSources(selection.Sources, selection.Config);
        var testIds = SelectTests(original, options.Many("test"));
        var data = ApplyFilter(options, original, selection.Mode, selection.Config);
        var analysis = DatasetService.SelectRetests(data, selection.Mode, selection.Config);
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
            retest = selection.Mode, records = original.Records.Count, filteredRecords = data.Records.Count,
            selectedRecords = analysis.Records.Count,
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

    internal static object Export(CommandOptions options)
    {
        var selection = ReadAnalysisInput(options, "output", "format", "outlier-sigma", "overwrite");
        string output = Path.GetFullPath(options.Required("output"));
        string format = options.One("format") ?? (Path.GetExtension(output).ToLowerInvariant() switch
        {
            ".csv" => "csv",
            ".xlsx" => "fail-xlsx",
            _ => throw new CommandUsageException("输出路径须使用 .csv 或 .xlsx。")
        });
        string extension = format switch
        {
            "csv" => ".csv",
            "fail-xlsx" => ".xlsx",
            _ => throw new CommandUsageException("--format 可填写 csv 或 fail-xlsx。")
        };
        if (!Path.GetExtension(output).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new CommandUsageException($"输出路径须使用 {extension} 扩展名。");
        bool overwrite = options.Flag("overwrite");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (selection.Sources.Any(source => source.Path.Equals(output, comparison)) ||
            new[] { options.One("ini"), options.One("filter"), options.One("catalog") }.Any(
                path => path != null && Path.GetFullPath(path).Equals(output, comparison)))
            throw new CommandUsageException("输出不能覆盖输入文件、配置、筛选文件或产品目录。");
        if (!overwrite && File.Exists(output)) throw new CommandUsageException("输出文件已存在。请使用其他路径或指定 --overwrite。");
        string? sigmaText = options.One("outlier-sigma");
        double? sigma = null;
        if (sigmaText != null)
        {
            if (!double.TryParse(sigmaText, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
                !double.IsFinite(parsed) || parsed <= 0)
                throw new CommandUsageException("--outlier-sigma 必须是大于 0 的有限数字。");
            sigma = parsed;
        }

        var original = DatasetService.LoadSources(selection.Sources, selection.Config);
        var tests = SelectTests(original, options.Many("test"));
        var data = ApplyFilter(options, original, selection.Mode, selection.Config);
        string? site = options.One("site"), wafer = options.One("wafer");
        string[] wafers = SelectGroup(data.Wafers, wafer, "晶圆");
        if (site != null) _ = SelectGroup(SummaryService.CollectSites(data.Items, data.Records), site, "Site");
        if (data.Records.Count == 0 || wafers.Length == 0) throw new InvalidDataException("筛选后没有可导出的记录。");
        var scopes = tests == null && site == null ? null : data.Items.Where(item => tests == null || tests.Contains(item.Id))
            .Select(item => new ExportTestScope(item.Id, site, wafer)).ToArray();
        var scope = new AnalyzerExportSelection(data, scopes).Prepare(wafers);
        if (format == "csv")
        {
            int records = IntegratedCsvService.Save(output, scope.Data, scope.Wafers, selection.Mode, sigma, selection.Config, overwrite, data);
            return new { path = output, format, records, wafers = scope.Wafers };
        }
        var result = FailChipXlsxService.Save(output, scope.Data, selection.Config, scope.Wafers, selection.Mode, sigma, overwrite, data);
        return new { path = output, format, result.Records, result.FailChips, result.RetestGoodChips, result.ReferenceSerial, wafers = scope.Wafers };
    }

    private static (CsvImportSource[] Sources, AnalyzerConfig Config, RetestMode Mode) ReadAnalysisInput(
        CommandOptions options, params string[] commandOptions)
    {
        string? productName = options.One("product");
        string[] registrations = options.Many("registration");
        string[] scopeOptions = ["test", "site", "wafer", "retest", "filter", .. commandOptions];
        CsvImportSource[] sources;
        AnalyzerConfig config;
        var defaultMode = RetestMode.Last;
        if (productName != null || registrations.Length > 0)
        {
            options.Allow(["catalog", "product", "registration", .. scopeOptions]);
            var store = CatalogCommands.Open(options);
            var product = CatalogCommands.FindProduct(store, productName ?? options.Required("product"));
            if (registrations.Length == 0) throw new CommandUsageException("请通过 --registration 选择已登记文件 ID。");
            foreach (string id in registrations)
                if (!product.Files.Any(file => file.Id == id)) throw new InvalidDataException($"找不到登记：{id}");
            sources = ManagedAnalysisService.Sources(product, registrations);
            var first = product.Files.Single(file => file.Id == sources[0].RegistrationId);
            config = ProductYieldService.DefaultConfig(product, first);
            defaultMode = product.RetestMode;
        }
        else
        {
            options.Allow(["file", "member", "sheet", "ini", "stdf-mode", "same-wafer", .. scopeOptions]);
            var raw = ReadSources(options);
            string? configPath = options.One("ini") ?? (File.Exists(AppSettings.LastConfigCopyPath) ? AppSettings.LastConfigCopyPath : null);
            if (configPath == null && raw.Any(DataFileService.NeedsLayout))
                throw new CommandUsageException("CSV 或 Excel 需要 --ini，或先在桌面分析器保存解析配置。");
            config = configPath == null ? new AnalyzerConfig() : ConfigLoader.Load(configPath);
            bool sameWafer = options.Flag("same-wafer");
            var merge = new ImportOptions(sameWafer, "", true, false, AutoMatch: true, AutoWafer: !sameWafer);
            sources = raw.Select((source, index) => index == 0 ? source : source with { Options = merge }).ToArray();
        }
        var mode = ReadRetest(options.One("retest"), defaultMode);
        if (config.PreferGoodRetest && mode != RetestMode.Last)
            throw new CommandUsageException("当前 INI 启用了良品优先，复测口径须使用 last。");
        return (sources, config, mode);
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

    private static HashSet<string>? SelectTests(CsvParseResult data, string[] tests)
    {
        if (tests.Length == 0) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in tests)
        {
            var matches = data.Items.Where(item => MatchesTest(item, key)).Select(item => item.Id).ToArray();
            if (matches.Length == 0) throw new InvalidDataException($"找不到测项：{key}");
            ids.UnionWith(matches);
        }
        return ids;
    }

    private static string[] SelectGroup(IReadOnlyList<string> groups, string? name, string label)
    {
        if (name == null) return groups.ToArray();
        return groups.Contains(name, StringComparer.Ordinal) ? [name] : throw new InvalidDataException($"找不到{label}：{name}");
    }

    private static double? Finite(double? value) => value is double number && double.IsFinite(number) ? number : null;
}
