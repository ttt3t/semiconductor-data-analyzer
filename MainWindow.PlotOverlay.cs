using System.Windows;
using SemiconductorCsvAnalyzer.Controls;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class MainWindow
{
    private readonly record struct PlotSelection(TestItemData Item, string? Site, string? Wafer, double? Median);
    private sealed record OverlayCacheEntry(DetailRequest Request, bool Histogram, bool Scatter, DetailResult Result);
    private readonly List<PlotSelection> _histogramSelections = new(), _scatterSelections = new();
    private ScatterStackOrder? _descendingStack;
    private Dictionary<PlotSelection, OverlayCacheEntry> _overlayCache = new();

    private void PlotStack_Changed(object sender, RoutedEventArgs e)
    {
        if (Histogram == null || ScatterPlot == null) return;
        if (ReferenceEquals(sender, ChkHistogramStack))
        {
            ResetHistogramRange();
            if (ChkHistogramStack.IsChecked != true)
            {
                _histogramSelections.Clear();
                Histogram.SetOverlay([], 1, 0);
            }
        }
        else if (ChkScatterStack.IsChecked != true)
        {
            _scatterSelections.Clear();
            _descendingStack = null;
            ScatterPlot.SetOverlay([]);
        }
        if (_histogramSelections.Count == 0 && _scatterSelections.Count == 0) _overlayCache = new();
        ScheduleDetail();
    }

    private void RememberPlotSelection()
    {
        if (_currentItem == null || DgTestItems.SelectedItem is not TestItemSummary summary) return;
        var selection = new PlotSelection(summary.Data, summary.SiteFilter, summary.IsWaferCombined ? null : summary.Wafer, summary.Median);
        if (ChkHistogramStack?.IsChecked == true && !_histogramSelections.Contains(selection)) _histogramSelections.Add(selection);
        if (ChkScatterStack?.IsChecked == true && !_scatterSelections.Contains(selection)) _scatterSelections.Add(selection);
    }

    private static ((PlotOverlay<DetailResult>[] Layers, int Active) Histogram,
        (PlotOverlay<ScatterSeries>[] Layers, int Active) Scatter) BuildPlotOverlays(
        DetailRequest request, DetailResult current, PlotSelection[] histogram, PlotSelection[] scatter,
        Dictionary<PlotSelection, OverlayCacheEntry> cache, CancellationToken token)
    {
        if (histogram.Length == 0 && scatter.Length == 0) { cache.Clear(); return (([], -1), ([], -1)); }
        var histogramKeys = histogram.ToHashSet();
        var scatterKeys = scatter.ToHashSet();
        foreach (var stale in cache.Keys.Where(key => !histogramKeys.Contains(key) && !scatterKeys.Contains(key)).ToArray())
            cache.Remove(stale);

        bool IsActive(PlotSelection key) => key.Item == request.Item && key.Site == request.Site && key.Wafer == request.Wafer;
        foreach (var key in histogram.Concat(scatter).Distinct())
        {
            token.ThrowIfCancellationRequested();
            bool needsHistogram = histogramKeys.Contains(key), needsScatter = scatterKeys.Contains(key);
            // Histogram zoom crops the comparison window as a whole, so the underlying bins stay stable.
            var layerRequest = request with { Item = key.Item, Site = key.Site, Wafer = key.Wafer,
                HistogramRangeScale = 1, HistogramCenterOffset = 0,
                IncludeHistogram = needsHistogram, IncludeScatter = needsScatter };
            if (cache.TryGetValue(key, out var entry) && entry.Request == layerRequest &&
                entry.Histogram == needsHistogram && entry.Scatter == needsScatter) continue;

            var result = IsActive(key) && (!needsHistogram || (request.HistogramRangeScale == 1 && request.HistogramCenterOffset == 0))
                ? current : DetailCalculator.CalculateOverlay(layerRequest, needsHistogram, needsScatter, token);
            result = result with { Scatter = needsScatter ? result.Scatter.ForWaterfall(key.Item.DisplayFactor) : ScatterSeries.Empty };
            cache[key] = new(layerRequest, needsHistogram, needsScatter, result);
        }

        (PlotOverlay<T>[] Layers, int Active) Layers<T>(PlotSelection[] selections, Func<DetailResult, T> data, Func<DetailResult, bool> hasData)
        {
            var layers = new List<PlotOverlay<T>>(selections.Length);
            int currentIndex = -1;
            for (int i = 0; i < selections.Length; i++)
            {
                var key = selections[i];
                var result = cache[key].Result;
                if (!hasData(result)) continue;
                if (IsActive(key)) currentIndex = layers.Count;
                string unit = key.Item.ShownUnit;
                string name = key.Item.RetestAxis is { } axis ? $"re{key.Item.StepIndex} · {axis.TestName}" : key.Item.AnalysisLabel;
                string label = name + (key.Site == null ? "" : $" · Site {key.Site}") +
                    (key.Wafer == null ? "" : $" · Wafer {key.Wafer}") + (string.IsNullOrEmpty(unit) ? "" : $" ({unit})");
                var layer = new PlotOverlay<T>(label, unit, PlotOverlay.ColorAt(i), data(result));
                // The summary already has the median for this exact Site, wafer and display unit.
                if (selections == scatter && scatter.Length == 2 && scatter[0].Item.Id != scatter[1].Item.Id)
                    layer = layer with { Median = key.Median, Limits = ScatterPlotControl.LimitRange(key.Item.DisplayLowLimit, key.Item.DisplayHighLimit) };
                layers.Add(layer);
            }
            return (layers.ToArray(), currentIndex);
        }
        return (Layers(histogram, result => result, result => result.HistogramView.HasValue),
            Layers(scatter, result => result.Scatter, result => result.Scatter.RasterCount > 0));
    }
}
