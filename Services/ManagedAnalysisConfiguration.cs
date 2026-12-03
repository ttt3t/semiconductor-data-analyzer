using System.IO;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal sealed class ManagedAnalysisConfiguration(ProductCatalogStore store, string productId, Action<string> committed)
{
    internal ProductCatalogStore Store => store;
    internal ManagedProduct? Find() => store.Catalog.Products.FirstOrDefault(product => product.Id == productId);

    internal ManagedProduct Read() => Find() ?? throw new InvalidDataException("产品已移除。");

    internal static (string Definition, string Name, ManagedTestItemMatch Match, bool UseNewLimits) Key(ManagedProduct product) =>
        (ProductYieldService.Signature(product), product.Name, product.TestItemMatch, product.MergeUseNewLimits);

    internal static ManagedDataFile FirstRegistration(ManagedProduct product, IReadOnlyList<CsvImportSource> sources) =>
        product.Files.SingleOrDefault(file => file.Id == sources[0].RegistrationId) ??
            throw new InvalidDataException("当前分析对应的数据登记已移除。");

    internal static AnalyzerConfig SettingsConfig(ManagedProduct product, IReadOnlyList<CsvImportSource> sources)
    {
        var config = ProductYieldService.DefaultConfig(product, FirstRegistration(product, sources));
        var text = ProductIni.ApplySharedRules(config.IniText!, product);
        // The product's testflow selects CP/FT. Keep its standalone mode in the INI.
        return ConfigLoader.Parse(ProductIni.Write(text, product), config.ConfigFileName);
    }

    internal static ManagedProduct Edit(ManagedProduct original, AnalyzerConfig config, IReadOnlyList<CsvImportSource> sources,
        IReadOnlyDictionary<int, string> overrides)
    {
        var product = ProductCatalogStore.Clone(original);
        product.UuidTestNumbers = string.Join(",", config.UuidTestNumbers);
        product.IncludePartialPass = config.GoodRetestIncludePartialPass;
        product.PreferGoodRetest = config.PreferGoodRetest;
        if (product.PreferGoodRetest) product.RetestMode = RetestMode.Last;
        product.ConfigText = ProductIni.Write(config.IniText ?? ConfigLoader.Serialize(config), product);
        foreach (var (index, value) in overrides)
        {
            string? id = sources[index].RegistrationId;
            var file = product.Files.Single(item => item.Id == id);
            file.ConfigText = IniLayoutEditor.CopyReadLayout(
                file.ConfigText.Length == 0 ? product.ConfigText : file.ConfigText, ConfigLoader.Parse(value));
        }
        ProductYieldService.Validate(product);
        return product;
    }

    internal void Save(ManagedProduct original, ManagedProduct updated)
    {
        var latest = Read();
        if (Key(latest) != Key(original))
            throw new InvalidOperationException("产品配置已更新，请重新打开设置。");
        var catalog = ProductCatalogStore.Clone(store.Catalog);
        int index = catalog.Products.FindIndex(product => product.Id == productId);
        // A refresh may have finished while the analyzer was re-reading its inputs.
        updated.Snapshot = latest.Snapshot;
        catalog.Products[index] = updated;
        store.Save(catalog);
    }

    internal void NotifyCommitted() => committed(productId);
}
