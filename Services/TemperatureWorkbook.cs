using System.IO;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

internal enum TemperatureMode { Chips, All, Step }
internal sealed record TemperatureExport(string Path, int Chips, int Records, int SkippedUnmeasured, List<string> Sheets);

internal sealed partial class TemperatureSelection
{
    internal TemperatureExport Save(string path, TemperatureGroup[] selected, TemperatureMode mode, int step,
        bool overwrite, IProgress<string>? progress = null)
    {
        path = Path.GetFullPath(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension != ".xlsx" && !(mode == TemperatureMode.Step && extension == ".csv"))
            throw new InvalidDataException("请使用 .xlsx，指定温度模式还可使用 .csv。");
        if (product.Files.Any(f => f.FilePath.Length > 0 && Path.GetFullPath(f.FilePath).Equals(path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new InvalidDataException("不能覆盖登记的原始文件。");
        if (!overwrite && File.Exists(path)) throw new IOException("输出文件已存在，请更换文件名或指定 --overwrite。");
        if (selected.Length == 0) throw new InvalidDataException("请至少选择一种跨温组合。");
        int total = selected.Sum(g => g.Count);
        int skipped = mode == TemperatureMode.Step ? selected.Where(g => g.Pattern[step] == 'M').Sum(g => g.Count) : 0;
        if (skipped == total) throw new InvalidDataException("所选芯片在指定温度均未测。");
        CheckFiles();
        if (extension == ".csv")
        {
            var (data, _, _) = LoadStage(selected, step);
            IntegratedCsvService.SaveRows(path, data.Items, data.Records, overwrite: overwrite);
            return new(path, total - skipped, data.Records.Count, skipped, []);
        }

        var names = new List<string>();
        string Name(TemperatureGroup group, int index)
        {
            string label = index < 0 ? "清单" : Steps[index].Name;
            string name = $"{names.Count + 1}-{group.Pattern}-{label}";
            name = new string(name.Take(31).Select(c => c < ' ' || "[]:*?/\\".Contains(c) || char.IsSurrogate(c) ? '_' : c).ToArray()).TrimEnd('\'');
            names.Add(name);
            return name;
        }
        static (string, double?, uint) TextCell(string? text, uint style = 0) => (text ?? "", null, style);
        static (string, double?, uint) State(char code) => code switch
        {
            'P' => TextCell("Pass", 1), 'F' => TextCell("Fail", 2), 'U' => TextCell("无 HBIN", 3), _ => TextCell("未测", 4)
        };
        int records = 0;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var document = SpreadsheetDocument.Create(temp, SpreadsheetDocumentType.Workbook))
            {
                var workbook = document.AddWorkbookPart();
                workbook.Workbook = new Workbook();
                var styles = workbook.AddNewPart<WorkbookStylesPart>();
                styles.Stylesheet = ChipSheet.Styles([]);
                styles.Stylesheet.Save();
                var sheets = workbook.Workbook.AppendChild(new Sheets());
                if (mode != TemperatureMode.Step)
                {
                    string[] fields = ["判定", "HBIN", "SBIN", "原始 SN", "Site"];
                    string[] headers = new[] { "组合", "LOT", "Wafer", "X", "Y", "UUID" }
                        .Concat(Steps.SelectMany(s => fields.Select(field => $"{s.Label} {field}"))).ToArray();
                    foreach (var group in selected)
                    {
                        using var sheet = new ChipSheet(workbook, sheets, Name(group, -1), headers.Length);
                        sheet.WriteRow(headers.Select(h => TextCell(h, 5)));
                        foreach (var chip in group.Chips)
                        {
                            IEnumerable<(string, double?, uint)> Cells()
                            {
                                var first = chip.Readings.First(r => r != null)!;
                                yield return TextCell(group.Pattern, 6);
                                yield return TextCell(chip.Lot);
                                yield return TextCell(chip.Wafer);
                                yield return ("", first.X, 0);
                                yield return ("", first.Y, 0);
                                yield return TextCell(first.Uuid);
                                for (int i = 0; i < Steps.Length; i++)
                                {
                                    var r = chip.Readings[i];
                                    yield return State(group.Pattern[i]);
                                    yield return TextCell(r?.HBin);
                                    yield return TextCell(r?.SBin);
                                    yield return TextCell(r?.Serial);
                                    yield return TextCell(r?.Site);
                                }
                            }
                            sheet.WriteRow(Cells());
                        }
                    }
                }

                // Process one temperature at a time. Distinct layouts and limits stay on separate sheets.
                for (int i = 0; mode != TemperatureMode.Chips && i < Steps.Length; i++)
                {
                    if (mode == TemperatureMode.Step && i != step || selected.All(g => g.Pattern[i] == 'M')) continue;
                    progress?.Report($"读取并写入 {Steps[i].Label}");
                    using var operation = new AnalysisOperation(AnalysisOperation.Token);
                    var (data, _, patterns) = LoadStage(selected, i);
                    using var reader = new ChipSheet.RowReader(data.Items);
                    var byPattern = data.Records.Select((row, n) => (Row: row, Pattern: patterns[n])).ToLookup(p => p.Pattern, p => p.Row);
                    string[] headers = ["组合", "测试步骤", "LOT", "Wafer", "X", "Y", "原始 SN", "UUID", "Site", "HBIN", "SBIN", "判定"];
                    foreach (var group in selected.Where(g => g.Pattern[i] != 'M'))
                    {
                        using var sheet = new ChipSheet(workbook, sheets, Name(group, i), headers.Length + data.Items.Count);
                        sheet.WriteRow(headers.Concat(data.Items.Select(item => item.DisplayName)).Select(h => TextCell(h, 5)));
                        void Metadata(string title, Func<TestItemData, (string, double?, uint)> value) =>
                            sheet.WriteRow(new[] { TextCell(title, 6) }.Concat(Enumerable.Repeat(TextCell("", 6), headers.Length - 1))
                                .Concat(data.Items.Select(value)));
                        Metadata("#TestNumber", item => TextCell(item.TestNumber, 6));
                        Metadata("#Unit", item => TextCell(item.Unit, 6));
                        Metadata("#LSL", item => (item.NonNumericLowLimitText ?? "", item.LowLimit, 6));
                        Metadata("#USL", item => (item.NonNumericHighLimitText ?? "", item.HighLimit, 6));
                        foreach (var row in byPattern[group.Pattern])
                        {
                            reader.Read(row);
                            IEnumerable<(string, double?, uint)> Cells()
                            {
                                yield return TextCell(group.Pattern, 6);
                                yield return TextCell(Steps[i].Label);
                                yield return TextCell(row.Lot);
                                yield return TextCell(row.WaferId);
                                yield return ("", row.X, 0);
                                yield return ("", row.Y, 0);
                                yield return TextCell(row.ChipSerialNumber);
                                yield return TextCell(row.RetestUuid);
                                yield return TextCell(row.Site);
                                yield return TextCell(row.HBin);
                                yield return TextCell(row.SBin);
                                yield return State(group.Pattern[i]);
                                for (int c = 0; c < data.Items.Count; c++)
                                {
                                    if (!reader.Present(c)) { yield return TextCell("", 4); continue; }
                                    if (!reader.TryNumber(c, out double value)) { yield return TextCell(reader.Text(c), 3); continue; }
                                    var item = data.Items[c];
                                    yield return ("", value, value < item.LowLimit || value > item.HighLimit ? 2u : 0u);
                                }
                            }
                            sheet.WriteRow(Cells());
                            records++;
                        }
                    }
                }
                workbook.Workbook.Save();
            }
            AnalysisOperation.CheckCancellation();
            CheckFiles();
            File.Move(temp, path, overwrite);
            return new(path, total - skipped, mode == TemperatureMode.Chips ? total : records, skipped, names);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
