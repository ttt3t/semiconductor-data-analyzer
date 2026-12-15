using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

// Rounds follow physical chip encounters, independently of which tests have values.
// Runs and the scatter axis both use the order of the original first measurements.
internal sealed class RetestComparison
{
    internal CsvParseResult Runs { get; } = new();
    internal List<CsvParseResult> Parts { get; } = [];
    internal List<TestItemData> Items { get; } = [];
    internal List<List<CsvRecord>> Readings { get; } = [];

    internal static RetestComparison Build(CsvParseResult source, HashSet<CsvRecord>? included)
    {
        var result = new RetestComparison();
        var records = source.Records;
        var heads = new Dictionary<DatasetService.ChipIdentity, int>();
        var next = new int[records.Count];
        for (int i = records.Count - 1; i >= 0; i--)
        {
            if ((i & 1023) == 0) AnalysisOperation.CheckCancellation();
            var key = DatasetService.ChipKey(records[i]);
            if (heads.TryGetValue(key, out int later)) next[i] = later;
            heads[key] = i;
        }

        // Compute each round's row mapping once, shared by all numeric columns.
        var rounds = new List<List<int>>();
        result.Runs.Items = source.Items;
        for (int first = 0; first < records.Count; first++)
        {
            if ((first & 1023) == 0) AnalysisOperation.CheckCancellation();
            if (next[first] == 0 || heads[DatasetService.ChipKey(records[first])] != first) continue;
            var readings = new List<CsvRecord>();
            bool visible = false;
            for (int row = first; ; row = next[row])
            {
                int round = readings.Count;
                readings.Add(records[row]);
                if (included == null || included.Contains(records[row]))
                {
                    while (rounds.Count <= round) rounds.Add([]);
                    rounds[round].Add(row);
                    visible = true;
                }
                if (next[row] == 0) break;
            }
            if (!visible) continue;
            result.Runs.Records.Add(records[first]);
            result.Readings.Add(readings);
        }

        for (int round = 0; round < rounds.Count; round++)
        {
            AnalysisOperation.CheckCancellation();
            var rows = rounds[round];
            var part = DatasetService.CreateView(source, rows.ConvertAll(row => records[row]), sourceRows: rows.ToArray());
            foreach (var item in part.Items)
            {
                item.StepIndex = round;
                item.DisplayName += $"-re{round}";
            }
            result.Parts.Add(part);
        }
        if (result.Parts.Count == 0) return result;
        for (int test = 0; test < source.Items.Count; test++)
        {
            var axis = new RetestAxis(result.Runs.Records, result.Parts[0].Items[test].Values, source.Items[test].DisplayName);
            foreach (var part in result.Parts)
            {
                part.Items[test].RetestAxis = axis;
                result.Items.Add(part.Items[test]);
            }
        }
        return result;
    }
}
