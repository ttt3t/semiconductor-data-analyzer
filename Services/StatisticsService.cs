using System.Buffers;
using System.Runtime.InteropServices;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class StatisticsService
{
    internal sealed record SiteIndex(int[] Rows, int Count);

    public static double? CalculateSiteYieldSigma(TestItemData item)
        => CalculateSiteYieldSigma(item.Values, item.LowLimit, item.HighLimit);

    public static double? CalculateSiteYieldSigma(IReadOnlyList<TestValue> values, double? lowLimit, double? highLimit) =>
        CalculateSiteYieldSigma(values, lowLimit, highLimit, default);

    private static double? CalculateSiteYieldSigma(IReadOnlyList<TestValue> values, double? lowLimit, double? highLimit,
        ReadOnlySpan<double> ordered, SiteIndex? siteIndex = null)
    {
        int n = values.Count;
        if (n == 0) return null;
        if (siteIndex != null)
        {
            if (siteIndex.Count == 1) return 0;
            var counts = new (int Count, int InSpec)[siteIndex.Count];
            for (int i = 0; i < n; i++)
            {
                ref var entry = ref counts[siteIndex.Rows[i]];
                entry.Count++;
                double v = ordered[i];
                if (!(lowLimit.HasValue && v < lowLimit.Value || highLimit.HasValue && v > highLimit.Value))
                    entry.InSpec++;
            }
            return SiteSigma(counts);
        }
        var sites = new Dictionary<string, (int Count, int InSpec)>(StringComparer.Ordinal);
        if (values is TestValueColumn col)
        {
            for (int i = 0; i < n; i++)
            {
                string rawSite = col.GetRecordAt(i).Site;
                string site = string.IsNullOrWhiteSpace(rawSite) ? "(空)" : rawSite;
                double v = ordered.IsEmpty ? col.GetValueAt(i) : ordered[i];
                bool failed = (lowLimit.HasValue && v < lowLimit.Value) ||
                    (highLimit.HasValue && v > highLimit.Value);
                ref var counts = ref CollectionsMarshal.GetValueRefOrAddDefault(sites, site, out _);
                counts.Count++;
                if (!failed) counts.InSpec++;
            }
        }
        else if (values is IndexedTestValues idx)
        {
            for (int i = 0; i < n; i++)
            {
                string rawSite = idx.GetRecordAt(i).Site;
                string site = string.IsNullOrWhiteSpace(rawSite) ? "(空)" : rawSite;
                double v = ordered.IsEmpty ? idx.GetValueAt(i) : ordered[i];
                bool failed = (lowLimit.HasValue && v < lowLimit.Value) ||
                    (highLimit.HasValue && v > highLimit.Value);
                ref var counts = ref CollectionsMarshal.GetValueRefOrAddDefault(sites, site, out _);
                counts.Count++;
                if (!failed) counts.InSpec++;
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                var value = values[i];
                string site = string.IsNullOrWhiteSpace(value.Site) ? "(空)" : value.Site;
                bool failed = (lowLimit.HasValue && value.Value < lowLimit.Value) ||
                    (highLimit.HasValue && value.Value > highLimit.Value);
                ref var counts = ref CollectionsMarshal.GetValueRefOrAddDefault(sites, site, out _);
                counts.Count++;
                if (!failed) counts.InSpec++;
            }
        }
        return SiteSigma(sites.Values);
    }

    private static double SiteSigma(ICollection<(int Count, int InSpec)> sites)
    {
        double sum = 0;
        foreach (var s in sites)
            sum += 100.0 * s.InSpec / s.Count;
        double mean = sum / sites.Count;
        double varSum = 0;
        foreach (var s in sites)
        {
            double diff = 100.0 * s.InSpec / s.Count - mean;
            varSum += diff * diff;
        }
        return Math.Sqrt(varSum / sites.Count);
    }

    public static (double? Mean, double? Sigma) CalculateRobust(
        IReadOnlyList<TestValue> values, StatisticsResult original, bool removeOutliers, double sigmaMultiplier)
    {
        if (!double.IsFinite(sigmaMultiplier) || sigmaMultiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(sigmaMultiplier));
        int n = values.Count;
        if (n == 0) return (null, null);
        if (!removeOutliers) return (original.Mean, original.StdDev);
        if (!double.IsFinite(original.Mean) || !double.IsFinite(original.StdDev)) return (null, null);

        if (values is TestValueColumn col && col.TryGetContiguousValues(out var contiguous))
            return CalculateRobust(contiguous, original, removeOutliers, sigmaMultiplier);

        double[] rented = ArrayPool<double>.Shared.Rent(n);
        try
        {
            CopyValues(values, rented.AsSpan(0, n));
            return CalculateRobust(rented.AsSpan(0, n), original, removeOutliers, sigmaMultiplier);
        }
        finally { ArrayPool<double>.Shared.Return(rented); }
    }

    internal static (double? Mean, double? Sigma) CalculateRobust(
        ReadOnlySpan<double> values, StatisticsResult original, bool removeOutliers, double sigmaMultiplier)
    {
        if (!double.IsFinite(sigmaMultiplier) || sigmaMultiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(sigmaMultiplier));
        if (values.IsEmpty) return (null, null);
        if (!removeOutliers) return (original.Mean, original.StdDev);
        if (!double.IsFinite(original.Mean) || !double.IsFinite(original.StdDev)) return (null, null);

        // The bounds are based on the original population, not iteratively narrowed.
        double radius = sigmaMultiplier * original.StdDev;
        double lower = original.Mean - radius, upper = original.Mean + radius;
        double mean = 0, m2 = 0;
        int count = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double value = values[i];
            if (!double.IsFinite(value) || value < lower || value > upper) continue;
            count++;
            double delta = value - mean;
            mean += delta / count;
            m2 += delta * (value - mean);
        }
        return count == 0 ? (null, null) : (mean, Math.Sqrt(Math.Max(0, m2 / count)));
    }

    public static double? CalculateMedian(IReadOnlyList<TestValue> values)
    {
        int n = values.Count;
        if (n == 0) return null;

        // Selection only mutates the pooled copy, never the acquisition order.
        double[] buffer = ArrayPool<double>.Shared.Rent(n);
        try
        {
            var span = buffer.AsSpan(0, n);
            CopyValues(values, span);
            return ExactMedian(span, AnalysisOperation.Token);
        }
        finally { ArrayPool<double>.Shared.Return(buffer); }
    }

    internal static double ExactMedian(Span<double> values, CancellationToken token)
    {
        int middle = values.Length / 2;
        // Keep the runtime sort's ordering of NaNs and signed zeros for manually supplied lists.
        if (values.Length <= 32 || values.Contains(double.NaN) || MemoryMarshal.Cast<double, long>(values).Contains(long.MinValue))
        {
            token.ThrowIfCancellationRequested();
            values.Sort();
            return (values.Length & 1) != 0 ? values[middle] : values[middle - 1] * .5 + values[middle] * .5;
        }
        SelectRank(values, middle, token);
        if ((values.Length & 1) != 0) return values[middle];
        double lower = values[0];
        for (int i = 1; i < middle; i++) if (values[i] > lower) lower = values[i];
        return lower * .5 + values[middle] * .5;
    }

    // Three-way quickselect handles repeated codes in one partition. Bound the total
    // partition work and sort the remaining interval on adversarial input.
    internal static void SelectRank(Span<double> values, int rank, CancellationToken token)
    {
        long budget = 6L * values.Length;
        while (values.Length > 32 && (budget -= values.Length) >= 0)
        {
            token.ThrowIfCancellationRequested();
            double a = values[0], b = values[values.Length / 2], c = values[^1];
            if (a > b) (a, b) = (b, a);
            double pivot = c >= b ? b : c > a ? c : a;
            int left = 0, next = 0, right = values.Length;
            while (next < right)
            {
                double value = values[next];
                if (value < pivot)
                {
                    values[next++] = values[left];
                    values[left++] = value;
                }
                else if (value > pivot)
                {
                    values[next] = values[--right];
                    values[right] = value;
                }
                else next++;
            }
            if (rank < left) values = values[..left];
            else if (rank >= right) { values = values[right..]; rank -= right; }
            else return;
        }
        token.ThrowIfCancellationRequested();
        values.Sort();
    }

    internal readonly record struct Metrics(StatisticsResult Stats, double? RobustMean, double? RobustSigma, double? Median, double? SiteSigma)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public (double? Mean, double? Sigma) Robust => (RobustMean, RobustSigma);
    }

    internal static Metrics CalculateSummaryMetrics(IReadOnlyList<TestValue> values, double? lsl, double? usl,
        bool removeOutliers, double sigmaMultiplier, bool combineSites = false, SiteIndex? siteIndex = null,
        ReadOnlySpan<double> column = default)
    {
        if (!double.IsFinite(sigmaMultiplier) || sigmaMultiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(sigmaMultiplier));
        int n = values.Count;
        if (n == 0)
            return new(new StatisticsResult(), null, null, null, null);

        double[] buffer = ArrayPool<double>.Shared.Rent(n);
        try
        {
            var span = buffer.AsSpan(0, n);
            if (!column.IsEmpty && values is IndexedTestValues filtered) filtered.CopyValuesTo(span, column);
            else CopyValues(values, span);
            var stats = Calculate(span, lsl, usl);
            var robust = CalculateRobust(span, stats, removeOutliers, sigmaMultiplier);
            var siteSigma = combineSites ? CalculateSiteYieldSigma(values, lsl, usl, span, siteIndex) : null;
            double median = ExactMedian(span, AnalysisOperation.Token);
            return new(stats, robust.Mean, robust.Sigma, median, siteSigma);
        }
        finally { ArrayPool<double>.Shared.Return(buffer); }
    }

    public static StatisticsResult Calculate(IReadOnlyList<TestValue> values, double? lsl, double? usl)
    {
        int n = values.Count;
        if (n == 0)
            return new StatisticsResult();

        if (values is TestValueColumn col && col.TryGetContiguousValues(out var contiguous))
            return Calculate(contiguous, lsl, usl);

        double[] rented = ArrayPool<double>.Shared.Rent(n);
        try
        {
            CopyValues(values, rented.AsSpan(0, n));
            return Calculate(rented.AsSpan(0, n), lsl, usl);
        }
        finally { ArrayPool<double>.Shared.Return(rented); }
    }

    internal static StatisticsResult Calculate(ReadOnlySpan<double> values, double? lsl, double? usl)
    {
        int n = values.Length;
        if (n == 0)
            return new StatisticsResult();

        double mean = values[0];
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        int below = 0, above = 0, inSpec = 0;
        bool hasLsl = lsl.HasValue, hasUsl = usl.HasValue;
        double lslVal = lsl.GetValueOrDefault(), uslVal = usl.GetValueOrDefault();

        for (int i = 0; i < n; i++)
        {
            double x = values[i];
            mean += (x - mean) / (i + 1);
            if (x < min) min = x;
            if (x > max) max = x;
            bool lowFail = hasLsl && x < lslVal;
            bool highFail = hasUsl && x > uslVal;
            if (lowFail) below++;
            if (highFail) above++;
            // Count each sample once, including malformed overlapping limits.
            if (!lowFail && !highFail) inSpec++;
        }

        // Keep constant columns exact, including non-binary decimals such as 0.1.
        double varSum = 0;
        for (int i = 0; i < n; i++)
        {
            double d = values[i] - mean;
            varSum += d * d;
        }

        double sigma = Math.Sqrt(varSum / n);

        var result = new StatisticsResult
        {
            Count = n,
            Mean = mean,
            StdDev = sigma,
            Min = min,
            Max = max,
            BelowLsl = below,
            AboveUsl = above,
            InSpec = inSpec,
            InSpecPercent = 100.0 * inSpec / n
        };

        if (sigma == 0)
            return result;

        if (hasLsl && hasUsl)
        {
            result.Cp = (uslVal - lslVal) / (6 * sigma);
            double cpu = (uslVal - mean) / (3 * sigma);
            double cpl = (mean - lslVal) / (3 * sigma);
            result.Cpk = Math.Min(cpu, cpl);
            result.Cpu = cpu;
            result.Cpl = cpl;
        }
        else if (hasUsl)
        {
            result.Cpu = (uslVal - mean) / (3 * sigma);
            result.Cpk = result.Cpu;
        }
        else if (hasLsl)
        {
            result.Cpl = (mean - lslVal) / (3 * sigma);
            result.Cpk = result.Cpl;
        }

        return result;
    }

    private static void CopyValues(IReadOnlyList<TestValue> source, Span<double> destination)
    {
        if (source is TestValueColumn col)
        {
            col.CopyValuesTo(destination);
        }
        else if (source is IndexedTestValues idx)
        {
            idx.CopyValuesTo(destination);
        }
        else
        {
            for (int i = 0; i < destination.Length; i++)
                destination[i] = source[i].Value;
        }
    }
}
