using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class ScatterPlotControl
{
    private readonly record struct WaterfallRasterSize(int Width, int Height, double StampDpi, double FaceWidth, double FaceHeight,
        double MinX, double MaxX, double MinY, double MaxY, double ScaleX, double ScaleY, double OffsetX, double OffsetY, bool Connections);

    private const int MaxWaterfallPixels = 8_000_000;
    private readonly WaterfallCamera _waterfall = new();
    private readonly Dictionary<PlotOverlay<ScatterSeries>, BitmapSource> _waterfallImages = new();
    private WaterfallProjection? _waterfallProjection;
    private WaterfallRasterSize _waterfallRaster;
    private int _activeWaterfallLayer = -1;

    internal void SetFlatStack(bool flat)
    {
        if (_waterfall.Flat == flat) return;
        _waterfall.Flat = flat;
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
        const double left = 64, right = 34, top = 49, bottom = 45;
        if (!_hasPlot || size.Width < left + right + 44 || size.Height < top + bottom + 20) return;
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
            _dataMinX, _dataMaxX, _dataMinY, _dataMaxY, _scaleX, _scaleY, _offsetX, _offsetY, ShowConnections);
        if (_waterfallRaster != raster)
        {
            _waterfallRaster = raster;
            _waterfallImages.Clear();
        }

        GetVisibleRange(out double minX, out double maxX, out double minY, out double maxY);
        uint[]? pixels = null;
        foreach (var layer in _overlay)
        {
            if (_waterfallImages.ContainsKey(layer)) continue;
            pixels ??= new uint[width * height];
            Array.Clear(pixels);
            EnsureStamp(stampDpi);
            var marks = _chipMarks.CreateMask(layer.Data);
            RasterizePoints(layer.Data, pixels, null, marks, layer.Color, width, height, minX, maxX);
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * sizeof(uint));
            bitmap.Freeze();
            _waterfallImages.Add(layer, bitmap);
        }

        var xTicks = ChartAxis.Ticks(minX, maxX, Math.Max(1, (int)(bounds.Width / 110)), integers: true)
            .Select(x => (MapX(x) - _left, ChartAxis.Format(x))).ToArray();
        var yValues = ChartAxis.Ticks(minY, maxY, Math.Max(2, (int)(bounds.Height / 43)));
        double yStep = yValues.Count > 1 ? yValues[1] - yValues[0] : maxY - minY;
        var yTicks = yValues.Select(y => (MapY(y) - _top, ChartAxis.Format(y, yStep))).ToArray();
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
            }, activeLayer: _activeWaterfallLayer);
    }
}
