using System.Buffers;
using System.Collections;
using System.Runtime.InteropServices;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class SummaryService
{
    public static IReadOnlyList<TestItemSummary> Build(IReadOnlyList<TestItemData> items, IReadOnlyList<string> sites,
        bool combineSites, AnalyzerConfig config)
        => Build(items, sites, Array.Empty<string>(), combineSites, true, config);

    public static IReadOnlyList<TestItemSummary> Build(IReadOnlyList<TestItemData> items, IReadOnlyList<string> sites,
        IReadOnlyList<string> wafers, bool combineSites, bool combineWafers, AnalyzerConfig config)
    {
        AnalysisOperation.CheckCancellation();
        int itemCount = items.Count;
        if (itemCount == 0) return new List<TestItemSummary>();
        bool reportProgress = ImportProgress.IsActive;
        bool onDisk = items[0].Values.OnSsd;
        var options = new ParallelOptions
        {
            CancellationToken = AnalysisOperation.Token,
            MaxDegreeOfParallelism = onDisk ? AnalysisOperation.Storage.Workers(items.Max(item => item.Values.Count)) : -1
        };
        int completedItems = 0;
        var sharedRows = items.FirstOrDefault(i => i.Values.GroupRows != null)?.Values.GroupRows;

        if (combineSites && combineWafers)
        {
            if (itemCount == 1)
            {
                var single = items[0];
                return new List<TestItemSummary>(1)
                {
                    Create(single, null, null, single.Values, single.Errors.Count, config)
                };
            }
            var combinedResults = new TestItemSummary[itemCount];
            StatisticsService.SiteIndex? siteIndex = null;
            if (sharedRows != null)
            {
                // Preserve the order of first site occurrence for identical floating-point sums.
                var codes = new Dictionary<string, int>(StringComparer.Ordinal);
                int[] map = new int[sharedRows.Count];
                for (int row = 0; row < map.Length; row++)
                {
                    if ((row & 4095) == 0) AnalysisOperation.CheckCancellation();
                    string name = sharedRows[row].SiteKey;
                    if (!codes.TryGetValue(name, out int code)) codes.Add(name, code = codes.Count);
                    map[row] = code;
                }
                siteIndex = new(map, codes.Count);
            }
            // Test Item rows belong to the loaded view. Scrolling and sorting only use these in-memory values.
            Parallel.For(0, itemCount, options, i =>
            {
                var item = items[i];
                combinedResults[i] = Create(item, null, null, item.Values, item.Errors.Count, config,
                    item.Values.GroupRows == sharedRows ? siteIndex : null);
                if (reportProgress) ImportProgress.Report((double)Interlocked.Increment(ref completedItems) / itemCount);
            });
            return new List<TestItemSummary>(combinedResults);
        }

        string?[] waferGroups = combineWafers ? new string?[] { null } : wafers.Select(w => (string?)w).ToArray();
        string?[] siteGroups = combineSites ? new string?[] { null } : sites as string[] ?? sites.ToArray();
        int groupsPerItem = checked(waferGroups.Length * siteGroups.Length);
        if (groupsPerItem == 0) return new List<TestItemSummary>();

        var expandedResults = new TestItemSummary?[checked(itemCount * groupsPerItem)];

        var sharedGroups = sharedRows == null ? null : IndexGroups(sharedRows.Count, i => sharedRows[i]);

        Dictionary<(string? Wafer, string? Site), List<int>> IndexGroups(int count, Func<int, CsvRecord> recordAt)
        {
            var groups = new Dictionary<(string? Wafer, string? Site), List<int>>();
            for (int i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) AnalysisOperation.CheckCancellation();
                var record = recordAt(i);
                var key = (combineWafers ? null : record.WaferId, combineSites ? null : record.SiteKey);
                if (!groups.TryGetValue(key, out var indices)) groups[key] = indices = new();
                indices.Add(i);
            }
            return groups;
        }

        void BuildItem(int itemIndex)
        {
            AnalysisOperation.CheckCancellation();
            var item = items[itemIndex];
            var values = item.Values;
            bool shared = sharedGroups != null && values.GroupRows == sharedRows;
            var groups = shared ? sharedGroups! : IndexGroups(values.Count, values.GetRecordAt);
            var mask = shared ? values.Validity : null;
            List<int>? valid = mask == null ? null : new();
            var errors = new Dictionary<(string? Wafer, string? Site), int>();
            foreach (var error in item.Errors)
            {
                var key = (combineWafers ? null : error.WaferId, combineSites ? null : error.SiteKey);
                ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(errors, key, out _);
                count++;
            }
            // Site and wafer rows may be interleaved. Read each SSD column once, then
            // gather each group's samples in the original order from a worker-local buffer.
            using var scan = new SsdColumns.Scan(values.OnSsd);
            double[]? column = (values.OnSsd || mask != null) && values.Count != 0 ? ArrayPool<double>.Shared.Rent(values.Count) : null;
            try
            {
                if (column != null) values.CopyValuesTo(column);
                int offset = itemIndex * groupsPerItem;
                foreach (string? wafer in waferGroups)
                    foreach (string? site in siteGroups)
                    {
                        var key = (wafer, site);
                        groups.TryGetValue(key, out var indices);
                        if (indices != null && mask != null)
                        {
                            valid!.Clear();
                            foreach (int row in indices)
                            {
                                int index = mask.Ordinal(row);
                                if (index >= 0) valid.Add(index);
                            }
                            indices = valid.Count == 0 ? null : valid;
                        }
                        if (indices != null || errors.ContainsKey(key))
                            expandedResults[offset] = Create(item, site, wafer,
                                indices == null ? Array.Empty<TestValue>() : new IndexedTestValues(values, indices),
                                errors.GetValueOrDefault(key), config, column: column);
                        offset++;
                    }
            }
            finally { if (column != null) ArrayPool<double>.Shared.Return(column); }
            if (reportProgress) ImportProgress.Report((double)Interlocked.Increment(ref completedItems) / itemCount);
        }

        if (itemCount == 1) BuildItem(0);
        else Parallel.For(0, itemCount, options, BuildItem);

        return new GroupedSummaries(expandedResults, items, waferGroups, siteGroups, config);
    }

    // ListCollectionView needs stable row identities and non-generic IList. Empty combinations
    // only allocate a row when displayed, searched, sorted, exported or used by a Run.
    internal sealed class GroupedSummaries(TestItemSummary?[] rows, IReadOnlyList<TestItemData> items,
        string?[] wafers, string?[] sites, AnalyzerConfig config) : IReadOnlyList<TestItemSummary>, IList
    {
        private readonly int _stride = wafers.Length * sites.Length;
        private readonly Dictionary<int, int> _previousRunGroups = new();
        public int Count => rows.Length;
        public TestItemSummary this[int index] => rows[index] ??= Create(items[index / _stride],
            sites[index % sites.Length], wafers[index % _stride / sites.Length], Array.Empty<TestValue>(), 0, config);

        // Update just the old and new wafer/site across all tests, including cells hidden by retest selection.
        internal IEnumerable<TestItemSummary> RunRows(string site, string? wafer, int step = -1)
        {
            int w = wafers[0] == null ? 0 : Array.IndexOf(wafers, wafer);
            int s = sites[0] == null ? 0 : Array.IndexOf(sites, site);
            int next = wafer == null || w < 0 || s < 0 ? -1 : w * sites.Length + s;
            int previous = _previousRunGroups.GetValueOrDefault(step, -1);
            _previousRunGroups[step] = next;
            for (int i = 0; i < rows.Length; i += _stride)
            {
                if (step >= 0 && items[i / _stride].StepIndex != step) continue;
                if (previous >= 0 && previous != next) yield return this[i + previous];
                if (next >= 0) yield return this[i + next];
            }
        }

        public IEnumerator<TestItemSummary> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        object? IList.this[int i] { get => this[i]; set => throw new NotSupportedException(); }
        int IList.IndexOf(object? value) => value is TestItemSummary row ? Array.IndexOf(rows, row) : -1;
        bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
        void ICollection.CopyTo(Array array, int index)
        {
            foreach (var row in this) array.SetValue(row, index++);
        }
        object ICollection.SyncRoot => this;
        bool ICollection.IsSynchronized => false;
        bool IList.IsReadOnly => true;
        bool IList.IsFixedSize => true;
        int IList.Add(object? value) => throw new NotSupportedException();
        void IList.Insert(int index, object? value) => throw new NotSupportedException();
        void IList.Remove(object? value) => throw new NotSupportedException();
        void IList.RemoveAt(int index) => throw new NotSupportedException();
        void IList.Clear() => throw new NotSupportedException();
    }

    internal static List<string> CollectSites(IReadOnlyList<TestItemData> items, IReadOnlyList<CsvRecord>? records = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int maxSites = int.MaxValue;
        if (records != null && records.Count > 0)
        {
            var candidateSites = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < records.Count; i++)
                candidateSites.Add(records[i].SiteKey);
            maxSites = candidateSites.Count;
        }

        for (int i = 0; i < items.Count && seen.Count < maxSites; i++)
        {
            var item = items[i];
            var values = item.Values;
            for (int j = 0; j < values.Count; j++)
            {
                if (seen.Add(values.GetRecordAt(j).SiteKey) && seen.Count >= maxSites)
                    break;
            }
            if (seen.Count >= maxSites) break;
            var errors = item.Errors;
            for (int j = 0; j < errors.Count; j++)
            {
                if (seen.Add(errors[j].SiteKey) && seen.Count >= maxSites)
                    break;
            }
        }

        var sites = seen
            .OrderBy(NumericText.SortKey)
            .ThenBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (sites.Count == 0)
            sites.Add(CsvRecord.EmptySite);

        return sites;
    }

    private static TestItemSummary Create(TestItemData item, string? site, string? wafer, IReadOnlyList<TestValue> values, int errors,
        AnalyzerConfig config, StatisticsService.SiteIndex? siteIndex = null, ReadOnlySpan<double> column = default)
    {
        using var scan = new SsdColumns.Scan(item.Values.OnSsd);
        var metrics = StatisticsService.CalculateSummaryMetrics(values, item.LowLimit, item.HighLimit,
            config.RemoveOutliers, config.OutlierSigma, site == null, siteIndex, column);
        var stats = metrics.Stats;
        long.TryParse(item.BaseTestNumber, out long testNumber);
        double factor = item.DisplayFactor;
        var lsl = LimitDisplay.Present(item, false, config);
        var usl = LimitDisplay.Present(item, true, config);
        return new TestItemSummary
        {
            Data = item, SiteFilter = site, Wafer = wafer ?? TestItemSummary.CombinedWafer,
            IsWaferCombined = wafer == null, TestNumberValue = testNumber,
            LslText = lsl.Text, UslText = usl.Text,
            LslPresentation = lsl, UslPresentation = usl,
            Count = stats.Count,
            Fails = stats.Count - stats.InSpec,
            Max = stats.Count > 0 ? stats.Max * factor : null, Min = stats.Count > 0 ? stats.Min * factor : null,
            Eorr = errors,
            SiteSigma = metrics.SiteSigma,
            Mean = stats.Mean * factor, Median = metrics.Median * factor, Sigma = stats.StdDev * factor,
            RobustMean = metrics.RobustMean * factor, RobustSigma = metrics.RobustSigma * factor, Cpk = stats.Cpk, Cp = stats.Cp, InSpecPercent = stats.InSpecPercent
        };
    }
}
