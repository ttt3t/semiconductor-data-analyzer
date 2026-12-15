using System.Windows;
using System.Windows.Media;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class HistogramControl
{
    private sealed record WaterfallCache(Rect Face, double Dpi, bool Percentage, bool Log, bool Counts, bool Cumulative,
        HistogramHorizontalScale Scale, long[] Totals, DrawingGroup[] Layers, double[][] BarTops,
        (double, string)[] XTicks, (double, string)[] YTicks, string FrequencyTitle);

    private readonly WaterfallCamera _waterfall = new();
    private WaterfallProjection? _waterfallProjection;
    private WaterfallCache? _waterfallCache;
    private PlotOverlay<DetailResult>[] _overlay = [];
    private double _overlayScale = 1, _overlayOffset;
    private int _activeWaterfallLayer = -1;
    internal bool HasOverlay => _overlay.Length != 0;

    internal void SetFlatStack(bool flat)
    {
        if (_waterfall.Flat == flat) return;
        _waterfall.Flat = flat;
        _waterfallCache = null;
        _waterfall.Reset(this);
        InvalidatePlot();
    }

    internal void SetOverlay(PlotOverlay<DetailResult>[] layers, double scale, double centerOffset, int activeLayer = -1)
    {
        if (_overlayScale != scale || _overlayOffset != centerOffset || !_overlay.SequenceEqual(layers))
        {
            _overlay = layers;
            _overlayScale = scale;
            _overlayOffset = centerOffset;
            _waterfallCache = null;
            _waterfallProjection = null;
            if (!HasOverlay) _waterfall.Reset(this);
        }
        else if (_activeWaterfallLayer == activeLayer) return;
        _activeWaterfallLayer = activeLayer;
        InvalidatePlot();
    }

    private string OverlayToolTip(Point position)
    {
        string hint = _waterfall.Flat ? "二维同轴堆叠 · 滚轮缩放" : PlotWaterfall.Controls;
        if (_waterfallProjection is not { } scene || _waterfallCache is not { } cache)
            return hint;
        var hits = new List<string>();
        for (int i = 0; i < _overlay.Length; i++)
        {
            Point local = scene.Unproject(position, i);
            if (!scene.Face.Contains(local)) continue;
            var layer = _overlay[i];
            double value = cache.Scale.Unmap(local.X);
            var bins = layer.Data.Bins;
            int index = HistogramService.FindBin(bins, layer.Data.HistogramView!.Value.IntegerLimits.HasValue ? Math.Round(value) : value);
            if (index < 0 || bins[index].Count == 0 || local.Y < cache.BarTops[i][index]) continue;
            int count = bins[index].Count;
            string text = $"{layer.Label} · {ChartAxis.Format(value)} · {count} 个 · {FormatPercentage(Percentage(count, cache.Totals[i]))}";
            if (i == _activeWaterfallLayer) hits.Insert(0, "▶ " + text);
            else hits.Add(text);
        }
        if (hits.Count > 0) return string.Join("\n", hits) + "\n" + hint;
        return hint + "\n" + string.Join("\n", _overlay.Select(layer => layer.Label));
    }

    private void DrawOverlay(DrawingContext dc)
    {
        var size = RenderSize;
        dc.DrawRectangle(Brushes.White, null, new Rect(size));
        double left = ShowPercentage ? 66 : 60, right = ShowCumulativePercentage ? 55 : 35;
        const double top = 48, bottom = 45;
        if (size.Width < left + right + 44 || size.Height < top + bottom + 20) return;
        var face = new Rect(0, 0, size.Width - left - right, size.Height - top - bottom);
        var bounds = new Rect(left, top, face.Width, face.Height);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var cache = _waterfallCache;
        if (cache == null || (cache.Face, cache.Dpi, cache.Percentage, cache.Log, cache.Counts, cache.Cumulative) !=
            (face, dpi, ShowPercentage, AutoLogFrequency, ShowBinCounts, ShowCumulativePercentage))
        {
            double from = _overlay.Min(layer => layer.Data.HistogramView!.Value.From);
            double to = _overlay.Max(layer => layer.Data.HistogramView!.Value.To);
            double span = to - from;
            if (!double.IsFinite(span) || span <= 0) return;
            double center = from + span * (.5 + _overlayOffset), radius = span * _overlayScale / 2;
            if (double.IsFinite(center - radius) && double.IsFinite(center + radius) && center - radius < center + radius)
                (from, to) = (center - radius, center + radius);
            var scale = new HistogramHorizontalScale(from, to, 0, face.Width, []);
            var totals = _overlay.Select(layer => layer.Data.Bins.Sum(bin => (long)bin.Count)).ToArray();
            double Frequency(int count, int i) => ShowPercentage ? Percentage(count, totals[i]) : count;
            double maximum = 0, minimum = double.PositiveInfinity;
            for (int i = 0; i < _overlay.Length; i++)
                foreach (var bin in _overlay[i].Data.Bins)
                    if (bin.Count > 0 && bin.To >= from && bin.From <= to)
                    {
                        double frequency = Frequency(bin.Count, i);
                        maximum = Math.Max(maximum, frequency);
                        minimum = Math.Min(minimum, frequency);
                    }
            if (maximum <= 0) maximum = 1;
            bool log = AutoLogFrequency && maximum > 100 * minimum;
            double Transform(double frequency) => log ? Math.Log10(1 + frequency) : frequency;
            double maxPosition = Transform(maximum);
            double MapY(double frequency) => face.Height - Transform(frequency) / maxPosition * (face.Height - (ShowBinCounts ? 13 : 0));

            var drawings = new DrawingGroup[_overlay.Length];
            var barTops = new double[_overlay.Length][];
            for (int i = 0; i < _overlay.Length; i++)
            {
                var layer = _overlay[i];
                var fill = Freeze(new SolidColorBrush(layer.Color)
                    { Opacity = _waterfall.Flat ? Math.Clamp(.52 / Math.Sqrt(_overlay.Length), .16, .46) : .46 });
                var stroke = Freeze(new Pen(Freeze(new SolidColorBrush(layer.Color) { Opacity = .83 }), 1));
                bool integer = layer.Data.HistogramView!.Value.IntegerLimits.HasValue;
                var drawing = new DrawingGroup();
                using (DrawingContext graph = drawing.Open())
                {
                    barTops[i] = new double[layer.Data.Bins.Count];
                    for (int j = 0; j < layer.Data.Bins.Count; j++)
                    {
                        var bin = layer.Data.Bins[j];
                        if (bin.Count == 0 || bin.To < from || bin.From > to) continue;
                        double start = scale.Map(integer ? bin.From - .5 : bin.From);
                        double end = scale.Map(integer ? bin.To + .5 : bin.To);
                        double frequency = Frequency(bin.Count, i);
                        double y = barTops[i][j] = MapY(frequency);
                        if (end > start) graph.DrawRectangle(fill, stroke, new Rect(start, y, end - start, face.Height - y));
                        else graph.DrawLine(stroke, new Point(start, y), new Point(start, face.Height));
                        if (ShowBinCounts && end - start >= 26)
                        {
                            string text = ShowPercentage ? FormatPercentage(frequency) : bin.Count.ToString();
                            var label = ChartAxis.Text(this, text, 10, stroke.Brush);
                            graph.DrawText(label, new Point((start + end - label.Width) / 2, y - label.Height));
                        }
                    }
                    if (ShowCumulativePercentage && totals[i] > 0) DrawCumulativeLine(graph, layer.Data.Bins, scale, face, totals[i], stroke);
                }
                drawing.Freeze();
                drawings[i] = drawing;
            }

            int target = Math.Max(2, (int)(face.Height / 42));
            var yTicks = log && !ShowPercentage ? LogFrequencyTicks((int)maximum) : ChartAxis.Ticks(0, maximum, target, integers: !ShowPercentage);
            var displayYTicks = new List<(double, string)>();
            double previousY = double.PositiveInfinity;
            foreach (double tick in yTicks)
            {
                double y = MapY(tick);
                if (previousY - y < 24) continue;
                displayYTicks.Add((y, ShowPercentage ? FormatPercentage(tick) : ChartAxis.Format(tick)));
                previousY = y;
            }
            var xTicks = ChartAxis.Ticks(from, to, Math.Max(1, (int)(face.Width / 100)))
                .Select(tick => (scale.Map(tick), ChartAxis.Format(tick))).ToArray();
            string title = ShowPercentage ? "频数（%）" : "频数（个）";
            if (log) title += " · 对数";
            _waterfallCache = cache = new(face, dpi, ShowPercentage, AutoLogFrequency, ShowBinCounts,
                ShowCumulativePercentage, scale, totals, drawings, barTops, xTicks, displayYTicks.ToArray(), title);
        }

        var projection = _waterfall.Project(bounds, face.Size, _overlay.Length);
        _waterfallProjection = projection;
        PlotWaterfall.Draw(dc, this, size, projection, _overlay, projection.Flat ? "直方图 · 二维堆叠" : "直方图瀑布", PlotOverlay.ValueTitle(_overlay),
            cache.FrequencyTitle, cache.XTicks, cache.YTicks, (graph, i) =>
            {
                if (i == _activeWaterfallLayer)
                {
                    void Reference(bool show, double? value, Pen pen)
                    {
                        if (show && cache.Scale.ReferencePosition(value) is double x)
                            graph.DrawLine(pen, new Point(x, 0), new Point(x, face.Height));
                    }
                    Reference(ShowLsl, Lsl, LslPen); Reference(ShowUsl, Usl, LslPen); Reference(ShowMean, Mean, MeanPen);
                    Reference(ShowThreeSigma, Mean - 3 * Sigma, SigmaPen); Reference(ShowThreeSigma, Mean + 3 * Sigma, SigmaPen);
                }
                graph.DrawDrawing(cache.Layers[i]);
            }, ShowCumulativePercentage, _activeWaterfallLayer);
    }
}
