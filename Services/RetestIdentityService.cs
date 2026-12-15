using System.Globalization;
using System.IO;
using System.Text;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class RetestIdentityService
{
    public const int CurrentEncoding = 1;

    internal static Reader? CreateReader(IReadOnlyList<TestItemData> items, AnalyzerConfig config) =>
        config.TestMode == TestAnalysisMode.FT && config.UuidTestNumbers.Count > 0 ? new(items, config) : null;

    internal static void SetMode(CsvRecord record, AnalyzerConfig config, Reader? reader)
    {
        record.IsFtIdentity = config.TestMode == TestAnalysisMode.FT;
        record.UseFtSerialIdentity = record.IsFtIdentity && reader == null;
        if (reader == null) return;
        record.RetestUuid = reader.Read(record);
        record.UuidTestNumbers = reader.Recipe;
        record.UuidEncoding = CurrentEncoding;
    }

    public static List<string> ParseTestNumbers(string text)
    {
        var result = new List<string>();
        foreach (string part in text.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out ulong number))
                throw new InvalidDataException($"Test Num 必须是非负整数：{part}");
            string key = number.ToString(CultureInfo.InvariantCulture);
            if (result.Contains(key)) throw new InvalidDataException($"UUID Test Num 重复：{key}");
            result.Add(key);
        }
        return result;
    }

    public sealed class Reader
    {
        private readonly string[][] _ids;
        private readonly HashSet<string> _missing;
        public string Recipe { get; }
        public string[] MissingTests { get; }
        public Reader(IReadOnlyList<TestItemData> items, AnalyzerConfig config)
        {
            var numbers = ParseTestNumbers(string.Join(",", config.UuidTestNumbers));
            if (numbers.Count == 0) throw new InvalidDataException("请指定至少一个 UUID Test Num。");
            Recipe = string.Join(",", numbers);
            var byNumber = items.Where(i => ulong.TryParse(i.BaseTestNumber, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                .GroupBy(i => ulong.Parse(i.BaseTestNumber, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture))
                .ToDictionary(g => g.Key, g => g.ToArray());
            var missingTests = new List<string>();
            _ids = numbers.Select(number =>
            {
                if (!byNumber.TryGetValue(number, out var matches)) { missingTests.Add(number); return Array.Empty<string>(); }
                if (matches.Length != 1 && !(matches.All(i => i.UnitMergeSlot > 0) &&
                    matches.Select(i => (i.Name, i.StdfChannel, i.UnitMergeSlot)).Distinct().Count() == 1))
                    throw new InvalidDataException($"UUID Test Num {number} 对应多个测试项，无法唯一读取，请先修正测试项定义。");
                return matches.Select(i => i.Id).ToArray();
            }).ToArray();
            MissingTests = missingTests.ToArray();
            _missing = config.MissingTokens.Concat(config.NotApplicableTokens).Concat(new[] { "NULL", "NaN", "Infinity", "+Infinity", "-Infinity", StdfParser.NotApplicableValue })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        public string Read(CsvRecord record)
        {
            if (record.PreferCachedUuid && record.UuidTestNumbers == Recipe)
                return ReadCached(record);
            var value = new StringBuilder();
            bool incomplete = false;
            foreach (var alternatives in _ids)
            {
                string? raw = null;
                foreach (string id in alternatives)
                    if (record.Measurements.TryGetOriginalText(id, out var text))
                    {
                        string candidate = text.Trim().ToString();
                        if (raw != null && raw != candidate) return "";
                        raw = candidate;
                    }
                if (raw == null) { incomplete = true; continue; }
                if (!ValidField(raw)) return "";
                if (_ids.Length > 1)
                {
                    if (value.Length > 0) value.Append('|');
                    value.Append(raw.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal));
                }
                else value.Append(raw);
            }
            return incomplete ? ReadCached(record) : value.ToString();
        }

        private bool ValidField(string field) => field.Length > 0 && !_missing.Contains(field) &&
            !field.StartsWith("STDF_INVALID(", StringComparison.Ordinal);

        private string ReadCached(CsvRecord record)
        {
            if (record.UuidTestNumbers != Recipe || record.RetestUuid == null) return "";
            string cached = record.RetestUuid.Trim();
            if (_ids.Length == 1) return ValidField(cached) ? cached : "";
            // Legacy multi-field concatenations cannot be split reliably. Never reuse them as verified IDs.
            return record.UuidEncoding == CurrentEncoding && ValidCachedTuple(cached) ? cached : "";
        }

        private bool ValidCachedTuple(string text)
        {
            var field = new StringBuilder(); int count = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\')
                {
                    if (++i == text.Length || text[i] is not ('\\' or '|')) return false;
                    field.Append(text[i]);
                }
                else if (c == '|')
                {
                    if (!ValidField(field.ToString().Trim())) return false;
                    count++; field.Clear();
                }
                else field.Append(c);
            }
            return ValidField(field.ToString().Trim()) && count + 1 == _ids.Length;
        }
    }

    internal static string Signature(AnalyzerConfig config) =>
        "UUID" + CurrentEncoding + ":" + config.TestMode + ":" + string.Join(",", config.UuidTestNumbers) + ":" +
        string.Join(",", config.MissingTokens.Concat(config.NotApplicableTokens));

    internal static void IncludeProductTokens(AnalyzerConfig file, AnalyzerConfig product)
    {
        // A sentinel declared at either level is never a valid DUT identifier.
        var known = file.MissingTokens.Concat(file.NotApplicableTokens).ToHashSet(StringComparer.OrdinalIgnoreCase);
        file.MissingTokens.AddRange(product.MissingTokens.Where(known.Add));
        file.NotApplicableTokens.AddRange(product.NotApplicableTokens.Where(known.Add));
    }

    public static CsvParseResult Prepare(CsvParseResult data, AnalyzerConfig config) =>
        Prepare(data, config, freshImport: false);

    internal static CsvParseResult Prepare(CsvParseResult data, AnalyzerConfig config, bool freshImport)
    {
        AnalysisOperation.CheckCancellation();
        string signature = Signature(config);
        if (data.RetestIdentitySignature == signature || config.TestMode == TestAnalysisMode.CP && data.Records.All(r => !r.IsFtIdentity)) return data;
        Reader? reader = CreateReader(data.Items, config);
        int missing = 0;
        // A fresh parser owns its rows. A mode change must leave earlier windows intact
        // and bind both values and errors to the new identities.
        var records = freshImport ? data.Records : data.Records.ConvertAll(r => r.Copy());
        foreach (var record in records)
        {
            AnalysisOperation.CheckCancellation();
            SetMode(record, config, reader);
            if (reader != null && record.RetestUuid == "") missing++;
        }
        var result = freshImport ? data : DatasetService.CreateView(data, records);
        if (freshImport) result.DeviceRows = DatasetService.BuildDeviceRows(records);
        result.RetestIdentitySignature = signature;
        result.MissingUuidCount = missing;
        result.RetestIdentityNotice = missing == 0 ? "" :
            $"FT UUID：{missing:N0} / {records.Count:N0} 条记录未读全指定值，已独立保留，不使用序列号或坐标合并。" +
            (reader!.MissingTests.Length > 0 ? "\n源数据未找到 Test Num：" + string.Join(", ", reader.MissingTests) : "");
        return result;
    }
}
