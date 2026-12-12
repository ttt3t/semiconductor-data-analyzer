using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static partial class CatalogCommands
{
    internal static object Temperature(CommandOptions options, bool export)
    {
        if (export) options.Allow("catalog", "product", "kind", "lot", "wafer", "pattern", "mode", "step", "output", "overwrite");
        else options.Allow("catalog", "product", "kind", "lot", "wafer");
        string kind = options.Required("kind").ToUpperInvariant();
        if (kind is not ("CP" or "FT")) throw new CommandUsageException("--kind 请选择 CP 或 FT。");
        var store = Open(options);
        var product = FindProduct(store, options.Required("product"));
        string? lot = options.One("lot"), wafer = options.One("wafer");
        var steps = product.Flow.Where(s => s.Kind == kind).ToArray();
        int index = -1;
        var mode = TemperatureMode.Chips;
        string output = "";
        bool overwrite = false;
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        if (export)
        {
            mode = options.Required("mode") switch
            {
                "chips" => TemperatureMode.Chips,
                "all" => TemperatureMode.All,
                "step" => TemperatureMode.Step,
                _ => throw new CommandUsageException("--mode 请选择 chips、all 或 step。")
            };
            if (mode == TemperatureMode.Step)
                index = Array.IndexOf(steps, Choose(steps, options.Required("step"), s => s.Id, s => s.Name, "测试步骤"));
            else if (options.One("step") != null) throw new CommandUsageException("仅 --mode step 可以指定 --step。");
            foreach (string code in options.Many("pattern")) patterns.Add(code.ToUpperInvariant());
            if (patterns.Count == 0 || patterns.Any(p => p.Length != steps.Length || p.Any(c => !"PFMU".Contains(c))))
                throw new CommandUsageException($"请按步骤顺序填写 {steps.Length} 位 --pattern，仅允许 P/F/M/U。可先运行 temperature-groups。");
            output = Path.GetFullPath(options.Required("output"));
            if (output.Equals(Path.GetFullPath(store.FilePath), StringComparison.OrdinalIgnoreCase))
                throw new CommandUsageException("不能覆盖产品目录。");
            overwrite = options.Flag("overwrite");
        }
        using var selection = ProductYieldService.ScanTemperatures(product, kind, lot, wafer);
        var context = new { product = product.Name, kind, lot, wafer, steps = selection.Steps.Select(s => new { s.Id, s.Name, s.Temperature }),
            product.RetestMode, product.PreferGoodRetest, product.IncludePartialPass, selection.MissingIdentity, selection.Warnings };
        if (!export)
            return new { context, total = selection.Groups.Sum(g => g.Count), groups = selection.Groups.Select(g => new { g.Pattern, g.States, g.Count }) };
        var chosen = selection.Groups.Where(g => patterns.Contains(g.Pattern)).ToArray();
        if (chosen.Length != patterns.Count)
            throw new InvalidDataException("没有匹配的组合：" + string.Join(", ", patterns.Except(chosen.Select(g => g.Pattern))));
        var result = selection.Save(output, chosen, mode, index, overwrite);
        return new { context, mode, step = index < 0 ? null : steps[index].Id, patterns, result.Path, result.Chips, result.Records,
            result.SkippedUnmeasured, result.Sheets };
    }
}
