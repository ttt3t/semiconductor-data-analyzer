using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public readonly record struct ScatterPoint(int Index, double Value, bool OutOfSpec)
{
    // Fits the existing struct padding on x64; no per-point identity objects.
    public int SourceIndex { get; init; }
}
public readonly record struct ScatterGroup(string Name, int StartIndex, int EndIndex);

// Owned by one descending stack. Only the detail worker adds layers, in selection order.
// First/last can source different tests from different records of one physical chip.
// All/only-retests must instead keep each acquisition at its own X position.
internal sealed class ScatterStackOrder(bool byRecord)
{
    private readonly Dictionary<CsvRecord, int> _records = new();
    private readonly Dictionary<DatasetService.ChipIdentity, int> _chips = new();
    internal int Count => byRecord ? _records.Count : _chips.Count;
    internal int LayerCount { get; private set; }

    internal int Position(CsvRecord row) => byRecord ? _records[row] : _chips[DatasetService.ChipKey(row)];

    internal void Append(TestValueColumn column, string? site, string? wafer, CancellationToken token)
    {
        // The first nonempty layer defines the ranks. Later layers only append
        // previously unseen chips, so gaps never shift the existing points.
        var scoped = site == null && wafer == null ? null : IndexedTestValues.ForScope(column, site, wafer, token);
        int count = scoped?.Count ?? column.Count;
        CsvRecord Row(int i) => scoped?.GetRecordAt(i) ?? column.GetRecordAt(i);
        if (Count == 0)
        {
            var values = new double[count];
            if (scoped == null) column.CopyValuesTo(values);
            else scoped.CopyValuesTo(values);
            var order = ScatterSeries.DescendingIndices(values);
            token.ThrowIfCancellationRequested();
            if (byRecord) _records.EnsureCapacity(count);
            else _chips.EnsureCapacity(count);
            foreach (int index in order) Add(Row(index));
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                Add(Row(i));
            }
        }
        LayerCount++;

        void Add(CsvRecord row)
        {
            if (byRecord) _records.TryAdd(row, _records.Count + 1);
            else _chips.TryAdd(DatasetService.ChipKey(row), _chips.Count + 1);
        }
    }
}

/// <summary>Every finite measurement. No sampled or aggregated levels.</summary>
public sealed class ScatterSeries
{
    public static ScatterSeries Empty { get; } = new();
    public ScatterPoint[] Points { get; private init; } = Array.Empty<ScatterPoint>();
    public int SampleCount { get; private init; }
    internal bool IsRetest { get; private init; }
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
        return new ScatterSeries { _identityValues = values, _waterfallFactor = factor, IsRetest = IsRetest,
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
        return _identityValues == null ? null : SourceRecord(_identityValues, row);
    }

    public ScatterSeries Scale(double factor) => factor == 1 ? this : new ScatterSeries
    {
        Points = Points.Select(p => p with { Value = p.Value * factor }).ToArray(),
        SampleCount = SampleCount, Minimum = Minimum * factor, Maximum = Maximum * factor,
        Order = Order, Groups = Groups, IsRetest = IsRetest, _identityValues = _identityValues
    };

    // Dense, completed columns of one view share row identities, even after filtering.
    // Retain one order per live view. Sparse columns sort their own valid rows.
    private sealed record SortedRows(ScatterOrder Order, string[]? Wafers, int[]? Indices, ScatterGroup[] Groups,
        TestValueColumn? Baseline, Dictionary<DatasetService.ChipIdentity, int>? Positions);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<CsvRecord>, SortedRows> Orders = new();

    private readonly record struct SortKey(int SourceIndex, int Wafer, double SiteNumber, string Site,
        double SerialNumber, string Serial);

    public static ScatterSeries BuildSorted(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        ScatterOrder order, CancellationToken token = default, IReadOnlyList<string>? waferOrder = null, bool trackChips = false,
        double displayFactor = 1) =>
        BuildOrdered(values, lsl, usl, order, token, waferOrder, trackChips, displayFactor, null);

    internal static int[] DescendingIndices(double[] numbers)
    {
        var indices = Enumerable.Range(0, numbers.Length).ToArray();
        // NaN sorts last, ties retain acquisition order.
        Array.Sort(indices, (a, b) =>
        {
            int comparison = numbers[b].CompareTo(numbers[a]);
            return comparison != 0 ? comparison : a.CompareTo(b);
        });
        return indices;
    }

    internal static ScatterSeries BuildOrdered(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        ScatterOrder order, CancellationToken token, IReadOnlyList<string>? waferOrder, bool trackChips,
        double displayFactor, RetestAxis? axis, ScatterStackOrder? stack = null)
    {
        token.ThrowIfCancellationRequested();
        if (stack != null)
            return BuildCore(values, lsl, usl, token, null, trackChips, displayFactor, stack);
        bool descending = order == ScatterOrder.ValueDescending;
        var baseline = descending ? axis?.Baseline : null;
        var rows = axis?.Firsts ?? (descending ? null : (values as TestValueColumn)?.DenseRows);
        if (rows == null || !Orders.TryGetValue(rows, out var saved) || saved.Order != order || saved.Baseline != baseline ||
            order == ScatterOrder.Wafer && !(saved.Wafers ?? []).SequenceEqual(waferOrder ?? []))
        {
            CsvRecord RecordAt(int i) => rows != null ? rows[i] : SourceRecord(values, i);
            int count = rows?.Count ?? values.Count;
            var positions = axis == null ? null : new Dictionary<DatasetService.ChipIdentity, int>(count);
            int[]? indices;
            ScatterGroup[] groups = [];
            if (descending)
            {
                var numbers = new double[count];
                if (baseline != null)
                {
                    Array.Fill(numbers, double.NaN);
                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        positions![DatasetService.ChipKey(RecordAt(i))] = i;
                    }
                    for (int i = 0; i < baseline.Count; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        numbers[positions![DatasetService.ChipKey(baseline.GetRecordAt(i))]] = baseline.GetValueAt(i);
                    }
                }
                else
                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        numbers[i] = NumberAt(values, i);
                    }
                indices = DescendingIndices(numbers);
            }
            else (indices, groups) = SortRecords(count, RecordAt, order, token, waferOrder);

            if (positions != null)
            {
                for (int i = 0; i < count; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    positions[DatasetService.ChipKey(RecordAt(indices?[i] ?? i))] = i + 1;
                }
                indices = null;
            }
            saved = new(order, order == ScatterOrder.Wafer ? waferOrder?.ToArray() : null, indices, groups, baseline, positions);
            if (rows != null) Orders.AddOrUpdate(rows, saved);
        }

        var series = BuildCore(values, lsl, usl, token, saved.Indices, trackChips, displayFactor);
        if (saved.Positions is { } ranks)
        {
            bool sorted = true;
            for (int i = 0; i < series.Points.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int x = ranks[DatasetService.ChipKey(series.RecordAtPoint(i)!)];
                if (i > 0 && x < series.Points[i - 1].Index) sorted = false;
                series.Points[i] = series.Points[i] with { Index = x };
            }
            if (!sorted) Array.Sort(series.Points, (a, b) => a.Index.CompareTo(b.Index));
        }
        else if (order == ScatterOrder.SerialNumber) return series;
        return new ScatterSeries { Points = series.Points, SampleCount = axis?.Firsts.Count ?? series.SampleCount,
            Minimum = series.Minimum, Maximum = series.Maximum, Order = order, Groups = saved.Groups,
            IsRetest = axis != null, _identityValues = series._identityValues };
    }

    private static (int[]? Indices, ScatterGroup[] Groups) SortRecords(int count, Func<int, CsvRecord> RecordAt,
        ScatterOrder order, CancellationToken token, IReadOnlyList<string>? waferOrder)
    {
        if (order == ScatterOrder.SerialNumber)
        {
            // Sequential SNs, including normalized Runs, need no sort keys or permutation.
            bool ordered = true;
            string previous = "";
            double previousNumber = 0;
            for (int i = 0; i < count; i++)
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
            if (ordered) return (null, []);
        }
        var keys = new SortKey[count];
        var wafers = new Dictionary<string, int>(StringComparer.Ordinal);
        if (order == ScatterOrder.Wafer && waferOrder != null)
            foreach (string wafer in waferOrder) wafers.TryAdd(wafer, wafers.Count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = RecordAt(i);
            int wafer = 0;
            if (order == ScatterOrder.Wafer && !wafers.TryGetValue(value.WaferId, out wafer))
                wafers[value.WaferId] = wafer = wafers.Count;
            string site = order == ScatterOrder.Site ? value.SiteKey : "";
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
        if (order == ScatterOrder.SerialNumber) return (indices, []);

        // Only one small descriptor per contiguous group; measurement points retain their compact layout.
        var groups = new List<ScatterGroup>();
        int start = 0;
        for (int i = 1; i <= keys.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (i < keys.Length && (order == ScatterOrder.Site
                ? keys[i].Site == keys[start].Site : keys[i].Wafer == keys[start].Wafer)) continue;
            string name = order == ScatterOrder.Site ? keys[start].Site : RecordAt(keys[start].SourceIndex).WaferId;
            groups.Add(new(string.IsNullOrWhiteSpace(name) ? "(空)" : name, start + 1, i));
            start = i;
        }
        token.ThrowIfCancellationRequested();
        return (indices, groups.ToArray());
    }

    private static CsvRecord SourceRecord(IReadOnlyList<TestValue> values, int row) => values switch
    {
        TestValueColumn column => column.GetRecordAt(row),
        IndexedTestValues selected => selected.GetRecordAt(row),
        _ => values[row].Record
    };

    private static double NumberAt(IReadOnlyList<TestValue> values, int row) => values switch
    {
        TestValueColumn column => column.GetValueAt(row),
        IndexedTestValues selected => selected.GetValueAt(row),
        _ => values[row].Value
    };

    public static ScatterSeries Build(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        CancellationToken cancellationToken = default, bool trackChips = false)
        => BuildCore(values, lsl, usl, cancellationToken, null, trackChips);

    private static ScatterSeries BuildCore(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        CancellationToken cancellationToken, int[]? indices, bool trackChips, double displayFactor = 1,
        ScatterStackOrder? stack = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var points = new ScatterPoint[values.Count];
        // Dense layers can scatter directly into the shared order while reading the
        // source column sequentially. Sparse layers keep only actual measurements.
        bool denseStack = stack != null && values.Count == stack.Count;
        int count = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (int i = 0; i < values.Count; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            int sourceIndex = indices == null ? i : indices[i];
            double value = NumberAt(values, sourceIndex);
            if (!double.IsFinite(value)) continue;
            int x = stack == null ? i + 1 : stack.Position(SourceRecord(values, sourceIndex));
            points[denseStack ? x - 1 : count] = new(x, value * displayFactor, (lsl.HasValue && value < lsl) || (usl.HasValue && value > usl))
                { SourceIndex = sourceIndex };
            count++;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        if (count == 0) return Empty;
        if (count != points.Length) Array.Resize(ref points, count);
        if (stack != null && !denseStack) Array.Sort(points, (a, b) => a.Index.CompareTo(b.Index));
        return new ScatterSeries { Points = points, SampleCount = stack?.Count ?? values.Count,
            Order = stack == null ? ScatterOrder.SerialNumber : ScatterOrder.ValueDescending,
            Minimum = min * displayFactor, Maximum = max * displayFactor,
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
