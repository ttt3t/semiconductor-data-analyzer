using System.Windows;
using System.Windows.Media;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class HistogramControl
{
    private PlotOverlay<DetailResult>[] _overlay = [];
    private double _overlayScale = 1, _overlayOffset;
    internal bool HasOverlay => _overlay.Length != 0;

    internal void SetOverlay(PlotOverlay<DetailResult>[] layers, double scale, double centerOffset)
    {
        if (_overlayScale == scale && _overlayOffset == centerOffset && _overlay.SequenceEqual(layers)) return;
        _overlay = layers;
        _overlayScale = scale;
        _overlayOffset = centerOffset;
        InvalidatePlot();
    }

    private string OverlayToolTip(Point position)
    {
        if (_horizontalScale is not { } scale || !PlotBounds.Contains(position))
            return string.Join("\n", _overlay.Select(layer => layer.Label));
        double value = scale.Unmap(position.X);
        return string.Join("\n", _overlay.Select(layer =>
        {
            var bins = layer.Data.Bins;
            int index = HistogramService.FindBin(bins, layer.Data.HistogramView?.IntegerLimits.HasValue == true ? Math.Round(value) : value);
            int count = index >= 0 ? bins[index].Count : 0;
            return $"{layer.Label} · {count} 个 · {FormatPercentage(Percentage(count, bins.Sum(bin => (long)bin.Count)))}";
        }));
    }

    private void DrawOverlay(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, Math.Max(0, w), Math.Max(0, h)));
        double left = ShowPercentage ? 74 : ChartAxis.PlotLeft;
        double right = w - (ShowCumulativePercentage ? 48 : ChartAxis.PlotRight);
        const double top = 49;
        double bottom = h - ChartAxis.PlotBottom;
        if (right - left < 30 || bottom - top < 20) return;

        double from = _overlay.Min(layer => layer.Data.HistogramView!.Value.From);
        double to = _overlay.Max(layer => layer.Data.HistogramView!.Value.To);
        double span = to - from;
        if (!double.IsFinite(span) || span <= 0) return;
        double center = from + span * (.5 + _overlayOffset), radius = span * _overlayScale / 2;
        if (double.IsFinite(center - radius) && double.IsFinite(center + radius) && center - radius < center + radius)
            (from, to) = (center - radius, center + radius);
        var plot = PlotBounds = new Rect(left, top, right - left, bottom - top);
        var scale = _horizontalScale = new HistogramHorizontalScale(from, to, left, plot.Width, []);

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
        double MapY(double frequency) => bottom - Transform(frequency) / maxPosition * (plot.Height - (ShowBinCounts ? 15 : 0));
        string frequencyTitle = ShowPercentage ? "频数（%）" : "频数（个）";
        ChartAxis.DrawTitle(dc, this, log ? "频数（对数）" : frequencyTitle, new Rect(6, 3, 100, 18));
        ChartAxis.DrawHeading(dc, this, "直方图堆叠", 110, right);
        PlotOverlay.DrawLegend(dc, this, _overlay, left, right, 23);
        ChartAxis.DrawTitle(dc, this, PlotOverlay.ValueTitle(_overlay), new Rect(left, bottom + ChartAxis.AxisTitleGap, plot.Width, 17));

        int target = Math.Max(2, (int)(plot.Height / 27));
        var yTicks = log && !ShowPercentage ? LogFrequencyTicks((int)maximum) : ChartAxis.Ticks(0, maximum, target, integers: !ShowPercentage);
        double previousY = double.PositiveInfinity;
        foreach (double tick in yTicks)
        {
            double y = MapY(tick);
            if (previousY - y < 15) continue;
            dc.DrawLine(GridPen, new Point(left, y), new Point(right, y));
            var label = ChartAxis.Text(this, ShowPercentage ? FormatPercentage(tick) : ChartAxis.Format(tick));
            dc.DrawText(label, new Point(left - 6 - label.Width, y - label.Height / 2));
            previousY = y;
        }
        foreach (double tick in ChartAxis.Ticks(from, to, Math.Max(1, (int)(plot.Width / 75))))
        {
            double x = scale.Map(tick);
            var label = ChartAxis.Text(this, ChartAxis.Format(tick));
            dc.DrawLine(GridPen, new Point(x, top), new Point(x, bottom));
            dc.DrawText(label, new Point(Math.Clamp(x - label.Width / 2, 0, Math.Max(0, w - label.Width)), bottom + ChartAxis.TickLabelGap));
        }

        dc.PushClip(new RectangleGeometry(plot));
        for (int i = 0; i < _overlay.Length; i++)
        {
            var layer = _overlay[i];
            var fill = Freeze(new SolidColorBrush(layer.Color) { Opacity = .36 });
            var stroke = Freeze(new Pen(Freeze(new SolidColorBrush(layer.Color) { Opacity = .73 }), .8));
            bool integer = layer.Data.HistogramView?.IntegerLimits.HasValue == true;
            foreach (var bin in layer.Data.Bins)
            {
                if (bin.Count == 0 || bin.To < from || bin.From > to) continue;
                double start = scale.Map(integer ? bin.From - .5 : bin.From);
                double end = scale.Map(integer ? bin.To + .5 : bin.To);
                double y = MapY(Frequency(bin.Count, i));
                if (end > start) dc.DrawRectangle(fill, stroke, new Rect(start, y, end - start, bottom - y));
                else dc.DrawLine(stroke, new Point(start, y), new Point(start, bottom));
                if (ShowBinCounts && end - start >= 26)
                {
                    var label = ChartAxis.Text(this, ShowPercentage ? FormatPercentage(Frequency(bin.Count, i)) : bin.Count.ToString(), 10, stroke.Brush);
                    dc.DrawText(label, new Point((start + end - label.Width) / 2, y - label.Height));
                }
            }
            if (ShowCumulativePercentage && totals[i] > 0) DrawCumulativeLine(dc, layer.Data.Bins, scale, plot, totals[i], stroke);
        }
        void Reference(bool show, double? value, Pen pen)
        {
            if (show && scale.ReferencePosition(value) is double x) dc.DrawLine(pen, new Point(x, top), new Point(x, bottom));
        }
        Reference(ShowLsl, Lsl, LslPen); Reference(ShowUsl, Usl, LslPen); Reference(ShowMean, Mean, MeanPen);
        Reference(ShowThreeSigma, Mean - 3 * Sigma, SigmaPen); Reference(ShowThreeSigma, Mean + 3 * Sigma, SigmaPen);
        dc.Pop();
        ChartAxis.DrawAxes(dc, AxisPen, plot);
        if (ShowCumulativePercentage)
        {
            dc.DrawText(ChartAxis.Text(this, "累计 %", 10, CumulativePen.Brush), new Point(right + 5, 4));
            DrawCumulativeAxis(dc, plot, target);
        }
    }
}
