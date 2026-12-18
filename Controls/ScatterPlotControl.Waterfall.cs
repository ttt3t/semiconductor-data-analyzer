using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class ScatterPlotControl
{
    private readonly record struct WaterfallRasterSize(int Width, int Height, double StampDpi, double FaceWidth, double FaceHeight,
        double MinX, double MaxX, double MinY, double MaxY, double ScaleX, double ScaleY, double OffsetX, double OffsetY,
        bool Connections, bool Dual, bool LimitRange);

    private const int MaxWaterfallPixels = 8_000_000;
    private readonly WaterfallCamera _waterfall = new();
    private readonly Dictionary<PlotOverlay<ScatterSeries>, BitmapSource> _waterfallImages = new();
    private WaterfallProjection? _waterfallProjection;
    private WaterfallRasterSize _waterfallRaster;
    private int _activeWaterfallLayer = -1;

    private bool DualAxis => _waterfall.Flat && _overlay.Length == 2 &&
        _overlay[0].Median is double left && double.IsFinite(left) &&
        _overlay[1].Median is double right && double.IsFinite(right);

    private readonly record struct CenteredAxis(double Median, double Radius)
    {
        internal double Offset(double value, double height) => (.5 - .5 * ((value - Median) / Radius)) * height;
        internal double ValueAt(double fraction) => Median + fraction * Radius;
    }

    private CenteredAxis LayerAxis(int index)
    {
        var layer = _overlay[index];
        double median = layer.Median!.Value;
        double radius;
        if (UseLimitRange && layer.Limits is { } limits)
            radius = Math.Max(Math.Abs(limits.Min - median), Math.Abs(limits.Max - median));
        else
            radius = Math.Max(median - layer.Data.Minimum, layer.Data.Maximum - median) * 1.1;
        if (radius == 0) radius = median == 0 ? 1 : Math.Abs(median) * .01;
        return new(median, radius / _scaleY);
    }

    internal void SetFlatStack(bool flat)
    {
        if (_waterfall.Flat == flat) return;
        _waterfall.Flat = flat;
        if (HasOverlay) UpdateVerticalRange();
        _waterfall.Reset(this);
        UpdateInteractionHelp();
        InvalidatePlot();
    }

    private Point ActiveFacePoint(Point screen)
    {
        var p = _waterfallProjection!.Value.Unproject(screen, _activeWaterfallLayer);
        return new Point(p.X + _left, p.Y + _top);
    }

    private void DrawWaterfall(DrawingContext dc)
    {
        _waterfallProjection = null;
        var size = RenderSize;
        const double top = 49, bottom = 45;
        if (!_hasPlot || size.Height < top + bottom + 20) return;
        double left = 64, right = 34;
        (double Offset, string Label)[] yTicks;
        string[]? rightLabels = null;
        GetVisibleRange(out double minX, out double maxX, out double minY, out double maxY);
        if (DualAxis)
        {
            var first = LayerAxis(0);
            var second = LayerAxis(1);
            int steps = Math.Clamp((int)((size.Height - top - bottom) / 68), 1, 6);
            yTicks = new (double, string)[2 * steps + 1];
            rightLabels = new string[yTicks.Length];
            double margin = 40;
            for (int i = 0; i < yTicks.Length; i++)
            {
                double fraction = (i - steps) / (double)steps;
                string a = ChartAxis.Format(first.ValueAt(fraction), first.Radius / steps);
                string b = ChartAxis.Format(second.ValueAt(fraction), second.Radius / steps);
                yTicks[i] = ((1 - fraction) * _plotH / 2, a);
                rightLabels[i] = b;
                margin = Math.Max(margin, Math.Max(ChartAxis.Text(this, a).Width, ChartAxis.Text(this, b).Width) + 14);
            }
            left = right = Math.Min(Math.Ceiling(margin), size.Width * .32);
        }
        else
        {
            var yValues = ChartAxis.Ticks(minY, maxY, Math.Max(2, (int)((size.Height - top - bottom) / 43)));
            double yStep = yValues.Count > 1 ? yValues[1] - yValues[0] : maxY - minY;
            yTicks = yValues.Select(y => (MapY(y) - _top, ChartAxis.Format(y, yStep))).ToArray();
        }
        if (size.Width < left + right + 44) return;
        var bounds = new Rect(left, top, size.Width - left - right, size.Height - top - bottom);
        var scene = _waterfall.Project(bounds, new Size(_plotW, _plotH), _overlay.Length);
        _waterfallProjection = scene;

        double dpi = PresentationSource.FromVisual(this) == null ? Math.Max(1.5, Dpi) : Dpi;
        double targetW = _plotW * dpi, targetH = _plotH * dpi;
        int budget = Math.Clamp(MaxWaterfallPixels / _overlay.Length, 1, MaxRasterPixels);
        double scale = Math.Min(1, Math.Min(Math.Sqrt(budget / (targetW * targetH)), Math.Min(8192 / targetW, 8192 / targetH)));
        int width = Math.Clamp((int)Math.Round(targetW * scale), 1, Math.Min(8192, budget));
        int height = Math.Clamp((int)Math.Round(targetH * scale), 1, Math.Min(8192, budget / width));
        double stampDpi = scale < 1 ? Math.Min(width / _plotW, height / _plotH) : dpi;
        var raster = new WaterfallRasterSize(width, height, stampDpi, _plotW, _plotH,
            _dataMinX, _dataMaxX, _dataMinY, _dataMaxY, _scaleX, _scaleY, _offsetX, _offsetY, ShowConnections, DualAxis, UseLimitRange);
        if (_waterfallRaster != raster)
        {
            _waterfallRaster = raster;
            _waterfallImages.Clear();
        }

        uint[]? pixels = null;
        for (int i = 0; i < _overlay.Length; i++)
        {
            var layer = _overlay[i];
            if (_waterfallImages.ContainsKey(layer)) continue;
            pixels ??= new uint[width * height];
            Array.Clear(pixels);
            EnsureStamp(stampDpi);
            var marks = _chipMarks.CreateMask(layer.Data);
            RasterizePoints(layer.Data, pixels, null, marks, layer.Color, width, height, minX, maxX, DualAxis ? LayerAxis(i) : null);
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * sizeof(uint));
            bitmap.Freeze();
            _waterfallImages.Add(layer, bitmap);
        }

        var xTicks = ChartAxis.Ticks(minX, maxX, Math.Max(1, (int)(bounds.Width / 110)), integers: true)
            .Select(x => (MapX(x) - _left, ChartAxis.Format(x))).ToArray();
        PlotWaterfall.Draw(dc, this, size, scene, _overlay, scene.Flat ? "散点图 · 二维堆叠" : "散点图瀑布", HorizontalAxisTitle,
            PlotOverlay.ValueTitle(_overlay), xTicks, yTicks, (graph, i) =>
            {
                if (i == _activeWaterfallLayer)
                {
                    void Reference(bool show, double? value, Pen pen)
                    {
                        if (!show || value is not double v || v < minY || v > maxY) return;
                        double y = MapY(v) - _top;
                        graph.DrawLine(pen, new Point(0, y), new Point(_plotW, y));
                    }
                    Reference(ShowLsl, Lsl, RedPen); Reference(ShowUsl, Usl, RedPen); Reference(ShowMean, Mean, MeanPen);
                    Reference(ShowThreeSigma, Mean - 3 * Sigma, SigmaPen); Reference(ShowThreeSigma, Mean + 3 * Sigma, SigmaPen);
                }
                // Points and connections already have separate alpha in the raster.
                graph.DrawImage(_waterfallImages[_overlay[i]], scene.Face);
            }, activeLayer: _activeWaterfallLayer, rightLabels: rightLabels);
    }
}
