using System.Globalization;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static partial class ProductYieldService
{
    private static void AddAnalytics(ManagedProduct product, AnalyzerConfig config, HBinClassifier? sbinClassifier, ManagementSnapshot snapshot,
        IGrouping<(string Kind, string Lot, string Wafer), KeyValuePair<DeviceKey, Dictionary<string, Observation>>> scope,
        SourceIndex sources, CancellationToken token, Dictionary<(string Lot, string Wafer), WaferBounds>? bounds)
    {
        bool Fail(Observation o) => o.HBin.Length > 0 && !HBinClassifier.IsGood(o.Disposition, product.IncludePartialPass);
        double cx = 0, cy = 0, radius = 0;
        if (scope.Key.Kind == "CP")
        {
            // SSD partitions use the whole-wafer bounds, even when a partition sees only a few dies.
            if (bounds == null)
            {
                var local = new WaferBounds();
                foreach (var device in scope)
                    if (device.Key.IdKind == DatasetService.ChipIdKind.Coordinates) local.Include(device.Key.X, device.Key.Y);
                foreach (var device in scope)
                    if (device.Key.IdKind == DatasetService.ChipIdKind.Coordinates) local.Measure(device.Key.X, device.Key.Y);
                if (local.Radius > 0) (cx, cy, radius) = (local.X, local.Y, local.Radius);
            }
            else if (bounds.TryGetValue((scope.Key.Lot, scope.Key.Wafer), out var whole))
                (cx, cy, radius) = (whole.X, whole.Y, whole.Radius);
        }
        foreach (var stage in product.Flow.Where(s => s.Kind == scope.Key.Kind))
        {
            token.ThrowIfCancellationRequested();
            foreach (string type in new[] { "HBIN", "SBIN" })
            {
                bool soft = type == "SBIN";
                var bins = new Dictionary<(string Period, string Bin, OriginalDisposition? Disposition), int>();
                var failures = new Dictionary<(string Period, string Bin), int>();
                foreach (var device in scope)
                {
                    token.ThrowIfCancellationRequested();
                    if (!device.Value.TryGetValue(stage.Id, out var observation)) continue;
                    string bin = BinStatisticsService.NormalizeBin(soft ? observation.SBin : observation.HBin);
                    string month = sources.Period(observation.TestTime);
                    OriginalDisposition? disposition = bin.Length == 0 ? null :
                        soft && sbinClassifier != null ? sbinClassifier.ClassifyNormalized(bin) :
                        observation.HBin.Length == 0 ? null : observation.Disposition;
                    var key = (month, bin, disposition);
                    bins[key] = bins.GetValueOrDefault(key) + 1;
                    if (Fail(observation))
                    {
                        var failure = (month, bin);
                        failures[failure] = failures.GetValueOrDefault(failure) + 1;
                    }
                }
                foreach (var (key, count) in bins)
                    snapshot.StageBins.Add(new(scope.Key.Kind, scope.Key.Lot, scope.Key.Wafer, stage.Id,
                        key.Period, type, key.Bin, key.Disposition, count));
                foreach (var (key, count) in failures)
                    snapshot.FailBins.Add(new()
                    {
                        Kind = scope.Key.Kind, Lot = scope.Key.Lot, Wafer = scope.Key.Wafer, StageId = stage.Id,
                        Period = key.Period, BinType = type, Bin = key.Bin.Length == 0 ? "未记录" : key.Bin,
                        Description = soft ? config.SBinDescriptions.GetValueOrDefault(key.Bin, "") : "", Count = count
                    });
            }
            if (radius <= 0 || !double.IsFinite(radius)) continue;
            var rings = Enumerable.Range(0, 4).Select(region => new ManagedRadialCount
            { Lot = scope.Key.Lot, Wafer = scope.Key.Wafer, StageId = stage.Id, Region = region, CenterX = cx, CenterY = cy, Radius = radius }).ToArray();
            foreach (var device in scope)
            {
                if (device.Key.IdKind != DatasetService.ChipIdKind.Coordinates || !device.Value.TryGetValue(stage.Id, out var reading)) continue;
                var point = device.Key;
                double normalized = Math.Sqrt((point.X - cx) * (point.X - cx) + (point.Y - cy) * (point.Y - cy)) / radius;
                int region = normalized <= .4 ? 0 : normalized <= .7 ? 1 : normalized <= .9 ? 2 : 3;
                rings[region].Total++;
                if (HBinClassifier.IsGood(reading.Disposition, product.IncludePartialPass)) rings[region].Good++;
            }
            snapshot.Radial.AddRange(rings);
        }
    }

    private readonly record struct RankedBin(string Code, decimal? Number)
    {
        public bool Precedes(RankedBin? other) => other is not { } candidate ||
            (Number is decimal number ? candidate.Number is not decimal otherNumber || number < otherNumber
                : candidate.Number == null && StringComparer.Ordinal.Compare(Code, candidate.Code) < 0);
    }

    private readonly record struct CombinedBin(string Code, string? FailureCode, OriginalDisposition? Disposition);

    private static CombinedBin CombineBin(ReadOnlySpan<Observation> observations, bool complete, bool soft, bool officialFailure,
        HBinClassifier? sbinClassifier, Dictionary<string, RankedBin> binCodes)
    {
        RankedBin? fail = null, partial = null, pass = null;
        RankedBin? hardFailure = null, partialFailure = null;
        bool hasHardFailure = false;
        foreach (var observation in observations)
        {
            string raw = soft ? observation.SBin : observation.HBin;
            bool hasHBin = observation.HBin.Length > 0;
            bool hard = hasHBin && observation.Disposition == OriginalDisposition.Fail;
            hasHardFailure |= hard;
            if (raw.Length == 0 || !hasHBin && sbinClassifier == null)
            {
                complete = false;
                continue;
            }
            if (!binCodes.TryGetValue(raw, out var bin))
            {
                string code = BinStatisticsService.NormalizeBin(raw);
                binCodes.Add(raw, bin = new(code, decimal.TryParse(code, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out decimal number) ? number : null));
            }
            var disposition = sbinClassifier?.ClassifyNormalized(bin.Code) ?? observation.Disposition;
            switch (disposition)
            {
                case OriginalDisposition.Pass:
                    if (bin.Precedes(pass)) pass = bin;
                    break;
                case OriginalDisposition.PartialPass:
                    if (bin.Precedes(partial)) partial = bin;
                    break;
                default:
                    if (bin.Precedes(fail)) fail = bin;
                    break;
            }
            if (officialFailure && hard && bin.Precedes(hardFailure)) hardFailure = bin;
            if (officialFailure && hasHBin && observation.Disposition == OriginalDisposition.PartialPass &&
                bin.Precedes(partialFailure)) partialFailure = bin;
        }
        // Both failure breakdowns attribute the same chips as the HBIN yield to the actual failing steps.
        string? failureCode = officialFailure ? (hasHardFailure ? hardFailure : partialFailure)?.Code ?? "" : null;
        if (fail is { } failed) return new(failed.Code, failureCode, OriginalDisposition.Fail);
        if (!complete) return new("", failureCode, null);
        if (partial is { } partialPass) return new(partialPass.Code, failureCode, OriginalDisposition.PartialPass);
        return new(pass?.Code ?? "", failureCode, pass.HasValue ? OriginalDisposition.Pass : null);
    }
}
