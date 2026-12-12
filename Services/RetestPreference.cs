using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class RetestPreference
{
    public static bool Replace(bool previousGood, bool nextGood, bool preferGood, RetestMode mode) =>
        preferGood ? nextGood || !previousGood : mode != RetestMode.First;

    public static List<CsvRecord> SelectWhole(IReadOnlyList<CsvRecord> records, RetestMode mode, AnalyzerConfig config)
    {
        if (mode is not (RetestMode.First or RetestMode.Last)) throw new ArgumentOutOfRangeException(nameof(mode));
        bool prefer = config.PreferGoodRetest && mode == RetestMode.Last;
        var classifier = prefer ? new HBinClassifier(config) : null;
        bool Good(CsvRecord r) => classifier != null && HBinClassifier.IsGood(classifier.Classify(r.HBin), config.GoodRetestIncludePartialPass);
        var chosen = new Dictionary<DatasetService.ChipIdentity, int>(records.Count);
        var include = new bool[records.Count];
        for (int index = 0; index < records.Count; index++)
        {
            AnalysisOperation.CheckCancellation();
            var row = records[index];
            ref int previous = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                chosen, DatasetService.ChipKey(row), out bool exists);
            if (exists)
            {
                if (!Replace(Good(records[previous]), Good(row), prefer, mode)) continue;
                include[previous] = false;
            }
            previous = index;
            include[index] = true;
        }
        // Preserve acquisition order and original identities; no raw measurements are copied or rewritten.
        var selected = new List<CsvRecord>(chosen.Count);
        for (int i = 0; i < records.Count; i++)
        {
            if ((i & 1023) == 0) AnalysisOperation.CheckCancellation();
            if (include[i]) selected.Add(records[i]);
        }
        return selected;
    }

    public static string Signature(AnalyzerConfig config) => config.PreferGoodRetest
        ? $"True|{config.GoodRetestIncludePartialPass}|{string.Join(',', config.PassHBins.Order(StringComparer.Ordinal))}|{string.Join(',', config.PartialPassHBins.Order(StringComparer.Ordinal))}"
        : "False";
}
