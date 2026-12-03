using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal static class ProductIni
{
    private const string ProductSection = "ManagedProduct";
    private const string FlowSection = "TestFlow";
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record ProductSettings(string Name, string Description, string UuidTestNumbers, bool IncludePartialPass,
        bool PreferGoodRetest, ManagedTestItemMatch TestItemMatch, bool MergeUseNewLimits, RetestMode RetestMode);

    internal static bool IsSection(string? name) => string.Equals(name, ProductSection, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, FlowSection, StringComparison.OrdinalIgnoreCase);

    internal static string ApplySharedRules(string ini, ManagedProduct product) => IniLayoutEditor.UpdateValues(ini, new[]
    {
        ("RetestIdentity", "UuidTestNumbers", product.UuidTestNumbers),
        ("RetestSelection", "PreferGoodRetest", product.PreferGoodRetest.ToString()),
        ("RetestSelection", "GoodRetestIncludePartialPass", product.IncludePartialPass.ToString())
    });

    internal static string Write(string ini, ManagedProduct product)
    {
        var settings = new ProductSettings(product.Name, product.Description, product.UuidTestNumbers, product.IncludePartialPass,
            product.PreferGoodRetest, product.TestItemMatch, product.MergeUseNewLimits, product.RetestMode);
        string root = string.Join("\n", Sections(ini).Where(line => !IsSection(line.Section)).Select(line => line.Text)).TrimEnd();
        var steps = product.Flow.Select((step, index) => $"Step{index + 1}={JsonSerializer.Serialize(step, Json)}");
        return root + "\n\n[ManagedProduct]\nSettings=" + JsonSerializer.Serialize(settings, Json) +
            "\n\n[TestFlow]\n" + string.Join("\n", steps) + "\n";
    }

    internal static bool TryRead(string ini, ManagedProduct product)
    {
        var sections = Sections(ini).Where(line => IsSection(line.Section)).ToArray();
        if (sections.Length == 0) return false;
        var settingsLine = sections.SingleOrDefault(line => string.Equals(line.Section, ProductSection, StringComparison.OrdinalIgnoreCase) &&
            line.Text.TrimStart().StartsWith("Settings=", StringComparison.OrdinalIgnoreCase)).Text;
        if (settingsLine == null) throw new InvalidDataException("产品 INI 缺少产品设置。");
        try
        {
            var settings = JsonSerializer.Deserialize<ProductSettings>(settingsLine[(settingsLine.IndexOf('=') + 1)..])
                ?? throw new InvalidDataException("产品 INI 的产品设置为空。");
            var flow = sections.Where(line => string.Equals(line.Section, FlowSection, StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Text.Trim()).Where(line => line.StartsWith("Step", StringComparison.OrdinalIgnoreCase))
                .Select(line => JsonSerializer.Deserialize<ProductTestStage>(line[(line.IndexOf('=') + 1)..])
                    ?? throw new InvalidDataException("产品 INI 中有空的测试步骤。")).ToList();
            product.Name = settings.Name ?? "";
            product.Description = settings.Description ?? "";
            product.UuidTestNumbers = settings.UuidTestNumbers ?? "";
            product.IncludePartialPass = settings.IncludePartialPass;
            product.PreferGoodRetest = settings.PreferGoodRetest;
            product.TestItemMatch = settings.TestItemMatch;
            product.MergeUseNewLimits = settings.MergeUseNewLimits;
            product.RetestMode = settings.RetestMode;
            product.Flow = flow;
            return true;
        }
        catch (JsonException ex) { throw new InvalidDataException("产品 INI 中的产品或测试流程格式无效。", ex); }
    }

    private static IEnumerable<(string Section, string Text)> Sections(string text)
    {
        string section = "";
        foreach (string raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1].Trim();
            yield return (section, raw);
        }
    }
}
