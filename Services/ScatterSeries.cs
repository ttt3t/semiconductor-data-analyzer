using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public readonly record struct ScatterPoint(int Index, double Value, bool OutOfSpec)
{
    // Fits the existing struct padding on x64; no per-point identity objects.
    public int SourceIndex { get; init; }
}
public readonly record struct ScatterGroup(string Name, int StartIndex, int EndIndex);

/// <summary>Every finite measurement. No sampled or aggregated levels.</summary>
public sealed class ScatterSeries
{
    public static ScatterSeries Empty { get; } = new();
    public ScatterPoint[] Points { get; private init; } = Array.Empty<ScatterPoint>();
    public int SampleCount { get; private init; }
    public double Minimum { get; private init; }
    public double Maximum { get; private init; }
    public ScatterOrder Order { get; private init; } = ScatterOrder.SerialNumber;
    public ScatterGroup[] Groups { get; private init; } = Array.Empty<ScatterGroup>();
    private IReadOnlyList<TestValue>? _identityValues;
    internal bool HasChipIdentities => _identityValues != null;
    private double _waterfallFactor;

    // The active plot owns the full series for selection. A waterfall layer needs just
    // the original numeric column and, only when reordered, the sorted row indexes.
    internal ScatterSeries ForWaterfall(double factor)
    {
        if (_identityValues == null || Points.Length != SampleCount) return this;
        var values = _identityValues;
        for (int i = 0; i < Points.Length; i++)
            if (Points[i].SourceIndex != i)
            {
                values = new IndexedTestValues(values, Points.Select(p => p.SourceIndex).ToArray());
                break;
            }
        return new ScatterSeries { _identityValues = values, _waterfallFactor = factor,
            Minimum = Minimum, Maximum = Maximum, SampleCount = SampleCount, Groups = Groups, Order = Order };
    }

    internal int RasterCount => _waterfallFactor == 0 ? Points.Length : SampleCount;
    internal int RasterStart(double x) => _waterfallFactor == 0 ? LowerBound(Points, x)
        : (int)Math.Clamp(Math.Ceiling(x) - 1, 0, SampleCount);
    internal ScatterPoint RasterPoint(int index)
    {
        if (_waterfallFactor == 0) return Points[index];
        double value = _identityValues switch
        {
            TestValueColumn column => column.GetValueAt(index),
            IndexedTestValues selected => selected.GetValueAt(index),
            _ => _identityValues![index].Value
        };
        return new(index + 1, value * _waterfallFactor, false);
    }
    internal CsvRecord? RecordAtPoint(int index)
    {
        int row = _waterfallFactor == 0 ? Points[index].SourceIndex : index;
        return _identityValues switch
        {
            TestValueColumn column => column.GetRecordAt(row),
            IndexedTestValues selected => selected.GetRecordAt(row),
            null => null,
            _ => _identityValues[row].Record
        };
    }

    public ScatterSeries Scale(double factor) => factor == 1 ? this : new ScatterSeries
    {
        Points = Points.Select(p => p with { Value = p.Value * factor }).ToArray(),
        SampleCount = SampleCount, Minimum = Minimum * factor, Maximum = Maximum * factor,
        Order = Order, Groups = Groups, _identityValues = _identityValues
    };

    // Dense, completed columns of one view share row identities, even after filtering.
    // Retain one order per live view. Sparse columns sort their own valid rows.
    private sealed record SortedRows(ScatterOrder Order, string[]? Wafers, int[]? Indices, ScatterGroup[] Groups);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<CsvRecord>, SortedRows> Orders = new();

    private readonly record struct SortKey(int SourceIndex, int Wafer, double SiteNumber, string Site,
        double SerialNumber, string Serial);

    public static ScatterSeries BuildSorted(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        ScatterOrder order, CancellationToken token = default, IReadOnlyList<string>? waferOrder = null, bool trackChips = false,
        double displayFactor = 1)
    {
        token.ThrowIfCancellationRequested();
        var rows = (values as TestValueColumn)?.DenseRows;
        if (rows != null && Orders.TryGetValue(rows, out var saved) && saved.Order == order &&
            (order != ScatterOrder.Wafer || (saved.Wafers ?? []).SequenceEqual(waferOrder ?? [])))
        {
            var prepared = BuildCore(values, lsl, usl, token, saved.Indices, trackChips, displayFactor);
            return new ScatterSeries { Points = prepared.Points, SampleCount = prepared.SampleCount,
                Minimum = prepared.Minimum, Maximum = prepared.Maximum, Order = order,
                Groups = saved.Groups, _identityValues = prepared._identityValues };
        }
        CsvRecord RecordAt(int i) => values switch
        {
            TestValueColumn column => column.GetRecordAt(i),
            IndexedTestValues selected => selected.GetRecordAt(i),
            _ => values[i].Record
        };
        if (order == ScatterOrder.SerialNumber)
        {
            // Sequential SNs, including normalized Runs, need no sort keys or permutation.
            bool ordered = true;
            string previous = "";
            double previousNumber = 0;
            for (int i = 0; i < values.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                string serial = RecordAt(i).SerialNumber;
                double number = NumericText.SortKey(serial);
                int comparison = previousNumber.CompareTo(number);
                if (i != 0 && (comparison > 0 || comparison == 0 && StringComparer.OrdinalIgnoreCase.Compare(previous, serial) > 0))
                { ordered = false; break; }
                previous = serial;
                previousNumber = number;
            }
            if (ordered)
            {
                if (rows != null) Orders.AddOrUpdate(rows, new(order, null, null, []));
                return BuildCore(values, lsl, usl, token, null, trackChips, displayFactor);
            }
        }
        var keys = new SortKey[values.Count];
        var wafers = new Dictionary<string, int>(StringComparer.Ordinal);
        if (order == ScatterOrder.Wafer && waferOrder != null)
            foreach (string wafer in waferOrder) wafers.TryAdd(wafer, wafers.Count);
        for (int i = 0; i < values.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = RecordAt(i);
            int wafer = 0;
            if (order == ScatterOrder.Wafer && !wafers.TryGetValue(value.WaferId, out wafer))
                wafers[value.WaferId] = wafer = wafers.Count;
            string site = order != ScatterOrder.Site ? "" : string.IsNullOrWhiteSpace(value.Site) ? "(空)" : value.Site;
            keys[i] = new(i, wafer, order == ScatterOrder.Site ? NumericText.SortKey(site) : 0, site,
                NumericText.SortKey(value.SerialNumber), value.SerialNumber);
        }
        int comparisons = 0;
        try
        {
            Array.Sort(keys, (a, b) =>
            {
                if ((++comparisons & 4095) == 0) token.ThrowIfCancellationRequested();
                int result = 0;
                if (order == ScatterOrder.Site)
                {
                    result = a.SiteNumber.CompareTo(b.SiteNumber);
                    if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(a.Site, b.Site);
                    if (result == 0) result = StringComparer.Ordinal.Compare(a.Site, b.Site);
                }
                else if (order == ScatterOrder.Wafer) result = a.Wafer.CompareTo(b.Wafer);
                if (result == 0) result = a.SerialNumber.CompareTo(b.SerialNumber);
                if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(a.Serial, b.Serial);
                // Stable ties retain acquisition order, including repeated test records.
                return result != 0 ? result : a.SourceIndex.CompareTo(b.SourceIndex);
            });
        }
        catch (InvalidOperationException) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); throw; }
        token.ThrowIfCancellationRequested();
        var indices = new int[keys.Length];
        for (int i = 0; i < keys.Length; i++) indices[i] = keys[i].SourceIndex;
        var series = BuildCore(values, lsl, usl, token, indices, trackChips, displayFactor);
        if (order == ScatterOrder.SerialNumber)
        {
            if (rows != null) Orders.AddOrUpdate(rows, new(order, null, indices, []));
            return series;
        }
        if (series.Points.Length == 0) return new ScatterSeries { Order = order };

        // Only one small descriptor per contiguous group; measurement points retain their compact layout.
        var groups = new List<ScatterGroup>();
        int start = 0;
        for (int i = 1; i <= keys.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (i < keys.Length && (order == ScatterOrder.Site
                ? keys[i].Site == keys[start].Site : keys[i].Wafer == keys[start].Wafer)) continue;
            string name = order == ScatterOrder.Site ? keys[start].Site : values[keys[start].SourceIndex].WaferId;
            groups.Add(new(string.IsNullOrWhiteSpace(name) ? "(空)" : name, start + 1, i));
            start = i;
        }
        token.ThrowIfCancellationRequested();
        var boundaries = groups.ToArray();
        if (rows != null) Orders.AddOrUpdate(rows, new(order, waferOrder?.ToArray(), indices, boundaries));
        return new ScatterSeries { Points = series.Points, SampleCount = series.SampleCount,
            Minimum = series.Minimum, Maximum = series.Maximum, Order = order, Groups = boundaries,
            _identityValues = series._identityValues };
    }

    public static ScatterSeries Build(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        CancellationToken cancellationToken = default, bool trackChips = false)
        => BuildCore(values, lsl, usl, cancellationToken, null, trackChips);

    private static ScatterSeries BuildCore(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        CancellationToken cancellationToken, int[]? indices, bool trackChips, double displayFactor = 1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var points = new ScatterPoint[values.Count];
        int count = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (int i = 0; i < values.Count; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            int sourceIndex = indices == null ? i : indices[i];
            double value = values switch
            {
                TestValueColumn column => column.GetValueAt(sourceIndex),
                IndexedTestValues selected => selected.GetValueAt(sourceIndex),
                _ => values[sourceIndex].Value
            };
            if (!double.IsFinite(value)) continue;
            points[count++] = new(i + 1, value * displayFactor, (lsl.HasValue && value < lsl) || (usl.HasValue && value > usl))
                { SourceIndex = sourceIndex };
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        if (count == 0) return Empty;
        if (count != points.Length) Array.Resize(ref points, count);
        return new ScatterSeries { Points = points, SampleCount = values.Count, Minimum = min * displayFactor, Maximum = max * displayFactor,
            _identityValues = trackChips ? values : null };
    }

    public static int LowerBound(ScatterPoint[] points, double index)
    {
        int lo = 0, hi = points.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (points[mid].Index < index) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    public static int LowerBoundGroup(ScatterGroup[] groups, double index)
    {
        int lo = 0, hi = groups.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (groups[mid].EndIndex + 0.5 < index) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
