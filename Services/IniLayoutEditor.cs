using System.Globalization;
using System.IO;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal enum LayoutSelection { Row, Rows, Column, Columns }

internal sealed record LayoutField(string Key, string Label, LayoutSelection Selection, Func<AnalyzerConfig, object> Read,
    bool Optional = false, string Section = "Layout")
{
    public bool IsRow => Selection is LayoutSelection.Row or LayoutSelection.Rows;
    public bool IsMultiple => Selection is LayoutSelection.Rows or LayoutSelection.Columns;
    public string Tooltip => Key;

    public string Value(AnalyzerConfig config)
    {
        var value = Read(config);
        return value is IEnumerable<int> list ? string.Join(",", list) : Convert.ToString(value, CultureInfo.InvariantCulture)!;
    }

    public int[] ReadPositions(string input)
    {
        input = input.Trim();
        if (Optional && input.Length == 0) return IsMultiple ? Array.Empty<int>() : new[] { 0 };
        var parts = IsMultiple ? input.Split(',', '，') : new[] { input };
        var positions = new SortedSet<int>();
        foreach (string part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int position) ||
                position < (Optional && !IsMultiple ? 0 : 1))
                throw new InvalidDataException($"{Label}需要{(IsMultiple ? "用逗号分隔的正整数" : Optional ? "非负整数（0 表示无）" : "正整数")}。");
            positions.Add(position);
        }
        return positions.ToArray();
    }
}

internal static class IniLayoutEditor
{
    private const string Identity = "IdentityColumns";
    internal static readonly LayoutField[] Fields =
    {
        new("TestItemRows", "测项名称行", LayoutSelection.Rows, c => CsvText.NameRows(c)),
        new("TestNumberRow", "测试编号行", LayoutSelection.Row, c => c.TestNumberRow, true),
        new("UnitRow", "单位行", LayoutSelection.Row, c => c.UnitRow, true),
        new("LowLimitRow", "下限行 (LSL)", LayoutSelection.Row, c => c.LowLimitRow, true),
        new("HighLimitRow", "上限行 (USL)", LayoutSelection.Row, c => c.HighLimitRow, true),
        new("SBinRow", "测项 SBIN 行", LayoutSelection.Row, c => c.SBinRow, true),
        new("HBinRow", "测项 HBIN 行", LayoutSelection.Row, c => c.HBinRow, true),
        new("DataStartRow", "数据起始行", LayoutSelection.Row, c => c.DataStartRow),
        new("TestItemStartColumn", "测项起始列", LayoutSelection.Column, c => c.TestItemStartColumn),
        new("TestItemColumns", "指定测项列", LayoutSelection.Columns, c => c.TestItemColumns, true),
        new("SerialNumberColumn", "芯片序列号 (SN)", LayoutSelection.Column, c => c.SerialNumberColumn, true, Identity),
        new("XColumn", "X 坐标", LayoutSelection.Column, c => c.XColumn, true, Identity),
        new("YColumn", "Y 坐标", LayoutSelection.Column, c => c.YColumn, true, Identity),
        new("SiteColumn", "测试站点 (Site)", LayoutSelection.Column, c => c.SiteColumn, true, Identity),
        new("WaferColumn", "晶圆号 (Wafer)", LayoutSelection.Column, c => c.WaferColumn, true, Identity),
        new("SBinColumn", "记录 SBIN", LayoutSelection.Column, c => c.SBinColumn, true, Identity),
        new("HBinColumn", "记录 HBIN", LayoutSelection.Column, c => c.HBinColumn, true, Identity),
        new("ProductColumn", "产品", LayoutSelection.Column, c => c.ProductColumn, true, Identity),
        new("ProgramColumn", "测试程序", LayoutSelection.Column, c => c.ProgramColumn, true, Identity),
        new("LotColumn", "批次 (Lot)", LayoutSelection.Column, c => c.LotColumn, true, Identity)
    };

    internal static string Apply(string original, AnalyzerConfig baseline, IReadOnlyDictionary<LayoutField, int[]> positions,
        bool skipRepeatedHeaders)
    {
        var changes = new List<(string Section, string Key, string Value)>();
        foreach (var (field, indices) in positions)
        {
            string value = string.Join(",", indices);
            if (value == field.Value(baseline)) continue;
            changes.Add((field.Section, field.Key, value));
        }
        if (skipRepeatedHeaders != baseline.SkipRepeatedHeaders)
            changes.Add(("Layout", "SkipRepeatedHeaders", skipRepeatedHeaders ? "true" : "false"));
        return ConfigLoader.Parse(UpdateValues(original, changes), baseline.ConfigFileName).IniText!;
    }

    internal static string UpdateValues(string original, IEnumerable<(string Section, string Key, string Value)> changes)
    {
        string ending = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        foreach (var (section, key, value) in changes)
            PatchValue(lines, section, key, value);
        return string.Join(ending, lines);
    }

    internal static string CopyReadLayout(string text, AnalyzerConfig config)
    {
        var values = Fields.Select(field => (field.Section, field.Key, field.Value(config))).ToList();
        values.Add(("Layout", "SkipRepeatedHeaders", config.SkipRepeatedHeaders.ToString()));
        values.Add(("File", "Encoding", config.EncodingName));
        values.Add(("File", "Delimiter", config.Delimiter == '\t' ? "\\t" : config.Delimiter.ToString()));
        values.Add(("File", "HasQuotedFields", config.HasQuotedFields.ToString()));
        return UpdateValues(text, values);
    }

    internal static string ReplaceSection(string text, string section, string body)
    {
        var lines = new List<string>();
        bool inSection = false;
        foreach (string raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                inSection = line[1..^1].Trim().Equals(section, StringComparison.OrdinalIgnoreCase);
            if (!inSection) lines.Add(raw);
        }
        return string.Join("\n", lines).TrimEnd() + "\n\n[" + section + "]\n" + body + "\n";
    }

    internal static string RemoveKey(string text, string key)
    {
        var lines = new List<string>();
        string section = "";
        foreach (string raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1].Trim();
            int equals = line.IndexOf('=');
            if (equals > 0 && !ConfigLoader.IsNamedSection(section) &&
                line[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add(raw);
        }
        return string.Join("\n", lines);
    }

    internal static string NormalizeNameRows(string original, IReadOnlyList<int> rows)
    {
        string ending = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        string section = "";
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1].Trim();
            if (ConfigLoader.IsNamedSection(section)) continue;

            int equals = line.IndexOf('=');
            if ((equals > 0 && line[..equals].Trim().Equals("TestItemRow", StringComparison.OrdinalIgnoreCase)) ||
                line is "; Optional hierarchical name rows; empty keeps TestItemRow." or
                    "; Multiple name rows, joined from top to bottom; empty keeps TestItemRow.")
                lines.RemoveAt(i--);
        }
        PatchValue(lines, "Layout", "TestItemRows", string.Join(",", rows));
        return string.Join(ending, lines);
    }

    private static void PatchValue(List<string> lines, string section, string key, string value)
    {
        int index = -1, sectionEnd = -1;
        string current = "";
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                current = line[1..^1].Trim();
                if (current.Equals(section, StringComparison.OrdinalIgnoreCase)) sectionEnd = i + 1;
                continue;
            }
            if (current.Equals(section, StringComparison.OrdinalIgnoreCase) && line.Length > 0)
                sectionEnd = i + 1;
            if (line.Length == 0 || line[0] is ';' or '#' || ConfigLoader.IsNamedSection(current)) continue;
            int equals = line.IndexOf('=');
            // The last occurrence also wins in legacy files with keys outside a section.
            if (equals > 0 && line[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                index = i;
        }
        if (index >= 0)
        {
            string line = lines[index];
            int start = line.IndexOf('=') + 1;
            while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
            int end = Math.Max(start, line.TrimEnd().Length);
            lines[index] = line[..start] + value + line[end..];
            return;
        }
        if (sectionEnd >= 0)
        {
            lines.Insert(sectionEnd, key + "=" + value);
            return;
        }
        int insertion = lines.Count;
        while (insertion > 0 && lines[insertion - 1].Length == 0) insertion--;
        if (insertion > 0) lines.Insert(insertion++, "");
        lines.Insert(insertion++, "[" + section + "]");
        lines.Insert(insertion, key + "=" + value);
    }
}
