using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class ScatterPlotControl : CachedPlotControl
{
    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(nameof(Values), typeof(IList<TestValue>), typeof(ScatterPlotControl),
            new FrameworkPropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty LslProperty =
        DependencyProperty.Register(nameof(Lsl), typeof(double?), typeof(ScatterPlotControl),
            new FrameworkPropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty UslProperty =
        DependencyProperty.Register(nameof(Usl), typeof(double?), typeof(ScatterPlotControl),
            new FrameworkPropertyMetadata(null, OnDataChanged));

    public IList<TestValue>? Values
    {
        get => (IList<TestValue>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public double? Lsl { get => (double?)GetValue(LslProperty); set => SetValue(LslProperty, value); }
    public double? Usl { get => (double?)GetValue(UslProperty); set => SetValue(UslProperty, value); }

    public double? Mean { get; private set; }
    public double? Sigma { get; private set; }
    public bool ShowLsl { get; private set; } = true;
    public bool ShowUsl { get; private set; } = true;
    public bool ShowMean { get; private set; }
    public bool ShowThreeSigma { get; private set; }
    private bool _showConnections = true;
    public bool ShowConnections
    {
        get => _showConnections;
        set
        {
            if (_showConnections == value) return;
            _showConnections = value;
            InvalidatePlot();
        }
    }

    // Reuse the detail worker's statistics. Drawing reference lines never scans the samples.
    public void SetReferenceLines(double? mean, double? sigma, bool showLsl, bool showUsl, bool showMean, bool showThreeSigma)
    {
        if (mean is double m && !double.IsFinite(m)) mean = null;
        if (sigma is double s && (!double.IsFinite(s) || s < 0)) sigma = null;
        if ((Mean, Sigma, ShowLsl, ShowUsl, ShowMean, ShowThreeSigma) ==
            (mean, sigma, showLsl, showUsl, showMean, showThreeSigma)) return;
        (Mean, Sigma, ShowLsl, ShowUsl, ShowMean, ShowThreeSigma) =
            (mean, sigma, showLsl, showUsl, showMean, showThreeSigma);
        InvalidatePlot();
    }

    public static readonly DependencyProperty IsYAxisLockedProperty =
        DependencyProperty.Register(nameof(IsYAxisLocked), typeof(bool), typeof(ScatterPlotControl),
            new FrameworkPropertyMetadata(false, (d, _) => ((ScatterPlotControl)d).UpdateYAxisLock()));

    public bool IsYAxisLocked
    {
        get => (bool)GetValue(IsYAxisLockedProperty);
        set => SetValue(IsYAxisLockedProperty, value);
    }

    private (double Min, double Max)? _lockedYRange;

    public static readonly DependencyProperty UseLimitRangeProperty = DependencyProperty.Register(
        nameof(UseLimitRange), typeof(bool), typeof(ScatterPlotControl), new FrameworkPropertyMetadata(false, (d, _) =>
        {
            var plot = (ScatterPlotControl)d;
            plot._lockedYRange = null;
            plot.UpdateVerticalRange();
            plot.InvalidatePlot();
            plot._overlayLayer.InvalidateVisual();
        }));
    public bool UseLimitRange { get => (bool)GetValue(UseLimitRangeProperty); set => SetValue(UseLimitRangeProperty, value); }

    public static (double Min, double Max)? LimitRange(double? lsl, double? usl)
    {
        if (lsl is not double low || usl is not double high || !double.IsFinite(low) || !double.IsFinite(high) || high <= low) return null;
        double half = (high - low) * .5;
        double min = low - half, max = high + half;
        return double.IsFinite(min) && double.IsFinite(max) ? (min, max) : null;
    }

    private void UpdateYAxisLock()
    {
        // The two axes have independent units. Lock their common zoom, never a
        // single absolute range that would leak into the next ordinary chart.
        if (DualAxis)
        {
            _lockedYRange = null;
            return;
        }
        if (IsYAxisLocked && _pointCount > 0)
        {
            double min = _dataMinY, max = _dataMaxY;
            if (_hasPlot) GetVisibleRange(out _, out _, out min, out max);
            _lockedYRange = (min, max);
        }
        else if (!IsYAxisLocked) _lockedYRange = null;
        UpdateVerticalRange();
        InvalidatePlot();
        _overlayLayer.InvalidateVisual();
    }

    private void UpdateVerticalRange()
    {
        if (DualAxis)
        {
            if (!IsYAxisLocked) _scaleY = 1;
            _offsetY = 0;
            return;
        }
        _scaleY = 1; _offsetY = 0;
        if (_pointCount == 0) return; // Keep the lock across the temporary empty series while loading another item.
        double min = HasOverlay ? _overlay.Min(layer => layer.Data.Minimum) : _series.Minimum;
        double max = HasOverlay ? _overlay.Max(layer => layer.Data.Maximum) : _series.Maximum;
        double pad = (max - min) * 0.05;
        if (pad <= 0) pad = Math.Max(Math.Abs(min) * 0.01, 1e-12);
        var range = (min - pad, max + pad);
        if (UseLimitRange && LimitRange(Lsl, Usl) is { } limits) range = limits;
        if (IsYAxisLocked)
        {
            _lockedYRange ??= range; // A lock enabled before selecting a test captures its first range.
            range = _lockedYRange.Value;
        }
        (_dataMinY, _dataMaxY) = range;
    }

    private ChartColors _colors = ChartColors.Default;
    private ScatterRaster.Palette _palette = ScatterRaster.Default;
    private Brush _selectionFill = ChartColors.Default.ScatterMark.ToBrush(48);
    private Pen _selectionPen = Freeze(new Pen(ChartColors.Default.ScatterMark.ToBrush(), .5));
    public ChartColors Colors
    {
        get => _colors;
        set
        {
            if (_colors == value) return;
            _colors = value;
            _palette = new(value);
            _selectionFill = value.ScatterMark.ToBrush(48);
            _selectionPen = Freeze(new Pen(value.ScatterMark.ToBrush(), .5));
            _waterfallImages.Clear();
            _overlayLayer.InvalidateVisual();
            InvalidatePlot();
        }
    }

    private static readonly Brush GridBrush = Freeze(new SolidColorBrush(Color.FromRgb(210, 210, 210)));
    private static readonly Brush CrossBrush = Freeze(new SolidColorBrush(Color.FromRgb(168, 168, 168)));
    private static readonly Brush LabelBg = Freeze(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)));
    private static readonly Pen AxisPen = Freeze(new Pen(Brushes.Black, .5));
    private static readonly Pen GridPen = Freeze(new Pen(GridBrush, .5));
    private static readonly Pen GroupPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(218, 223, 230))), .5));
    private static readonly Pen CrossPen = Freeze(new Pen(CrossBrush, .5));
    private static readonly Pen RedPen = Freeze(new Pen(Brushes.Red, 1));
    private static readonly Pen MeanPen = Freeze(new Pen(Brushes.Blue, 1.5));
    private static readonly Pen SigmaPen = Freeze(new Pen(Brushes.Orange, 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen LabelBorder = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(180, 180, 180))), .5));
    private static readonly Typeface UiTypeface = new("Segoe UI");
    private const string InteractionHelp = "滚轮缩放 · 左键平移 · 右键拖动框选 · 双击左键重置";
    private double Dpi => VisualTreeHelper.GetDpi(this).PixelsPerDip;
    public string Unit { get; private set; } = "";
    public string HorizontalAxisTitle => _series.Order switch
    {
        ScatterOrder.ValueDescending => _series.IsRetest ? "芯片序号（按 re0 值降序）" :
            HasOverlay ? "芯片序号（按首层值降序）" : "样本序号（值降序）",
        ScatterOrder.Site => _series.IsRetest ? "首测 Site" : "Site",
        ScatterOrder.Wafer => "Wafer",
        _ => _series.IsRetest ? "芯片序号（首测 SN）" : "样本序号"
    };

    private static T Freeze<T>(T f) where T : Freezable
    {
        if (f.CanFreeze) f.Freeze();
        return f;
    }

    private readonly OverlayLayer _overlayLayer;
    private readonly DispatcherTimer _hoverTimer;
    private readonly ScatterChipMarks _chipMarks = new();
    private bool[] _markedPoints = Array.Empty<bool>();
    private Point? _rightStart;
    private Point _rightPosition;
    private bool _selecting;
    private long _markRevision;
    public int ChipMarkCount => _chipMarks.Count;
    public event EventHandler? ChipMarksChanged;

    public void ClearChipMarks()
    {
        _markRevision++;
        CancelRightGesture();
        _chipMarks.Clear();
        _markedPoints = Array.Empty<bool>();
        _waterfallImages.Clear();
        // Raster scratch belongs to the renderer. It is reset at the next frame;
        // clearing marks must not change a buffer an in-progress frame enumerates.
        InvalidatePlot();
        ChipMarksChanged?.Invoke(this, EventArgs.Empty);
    }
    private int _batch;
    private long _renderCount;

    private double _scaleX = 1.0;
    private double _scaleY = 1.0;
    private double _offsetX;
    private double _offsetY;
    private Point? _dragStart;
    private double _dataMinX, _dataMaxX, _dataMinY, _dataMaxY;
    private double _left, _top, _plotW, _plotH;
    private bool _hasPlot;
    private Point? _hover;
    private ScatterSeries _series = ScatterSeries.Empty;
    private PlotOverlay<ScatterSeries>[] _overlay = [];
    private bool HasOverlay => _overlay.Length != 0;
    private int _pointCount;
    private FormattedText[] _groupLabels = Array.Empty<FormattedText>();
    private double _groupLabelDpi;

    // Real-time rasterization buffers (reused across frames, zero resize stretching).
    private WriteableBitmap? _pointBitmap;
    private double _pointBitmapDpi;
    private uint[] _pixelBuffer = Array.Empty<uint>();
    private byte[] _occupancy = Array.Empty<byte>();
    private double _stampDpi;
    private int _stampRadius;
    private (int X, int Y)[] _stampOffsets = Array.Empty<(int X, int Y)>();
    private const int MaxRasterPixels = 4_000_000;

    public ScatterPlotControl()
    {
        // Disable CachedPlotControl's static bitmap stretching; render every frame live.
        UseBitmapCache = false;
        Focusable = true;
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        // Native ToolTip popups can activate persistent automation work on the main grid.
        // Keep help in the existing lightweight overlay alongside the cursor coordinates.
        AutomationProperties.SetHelpText(this,
            "横轴：样本序号（从 1 开始）；纵轴：测量值。绘制视野内全部有效测量点，不抽样、不聚合。" + InteractionHelp);

        _overlayLayer = new OverlayLayer(this) { IsHitTestVisible = false };
        AddVisualChild(_overlayLayer);
        AddLogicalChild(_overlayLayer);
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(16) };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            _overlayLayer.InvalidateVisual();
        };
        LostMouseCapture += (_, _) => { _dragStart = null; CancelRightGesture(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _rightStart.HasValue) { CancelRightGesture(); e.Handled = true; }
        };
        Unloaded += (_, _) =>
        {
            _markRevision++;
            CancelRightGesture();
            _hoverTimer.Stop();
            _hover = null;
            ReleaseRasterBuffers();
            _overlayLayer.InvalidateVisual();
        };

        MouseWheel += OnMouseWheel;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        MouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
        MouseRightButtonDown += OnMouseRightButtonDown;
        MouseRightButtonUp += OnMouseRightButtonUp;
        _waterfall.Attach(this, () => HasOverlay);
    }

    private void ReleaseRasterBuffers()
    {
        _pointBitmap = null;
        _pointBitmapDpi = 0;
        _pixelBuffer = Array.Empty<uint>();
        _occupancy = Array.Empty<byte>();
        _waterfallImages.Clear();
        _waterfallProjection = null;
    }

    public void SetData(IList<TestValue>? values, double? lsl, double? usl, string unit = "")
    {
        Unit = unit ?? "";
        _batch++;
        Values = values;
        Lsl = lsl;
        Usl = usl;
        _batch--;
        RebuildPointCache();
    }

    public void SetSeries(ScatterSeries series, double? lsl, double? usl, string unit)
    {
        if (!HasOverlay && _lockedYRange is { } locked && MeasurementDisplay.ConversionFactor(Unit, unit) is double ratio)
            _lockedYRange = double.IsFinite(locked.Min * ratio) && double.IsFinite(locked.Max * ratio)
                ? (locked.Min * ratio, locked.Max * ratio) : null;
        _batch++;
        Values = null;
        Lsl = lsl;
        Usl = usl;
        Unit = unit ?? "";
        _batch--;
        ApplySeries(series);
    }

    internal void SetOverlay(PlotOverlay<ScatterSeries>[] layers, int activeLayer = -1)
    {
        if (_overlay.SequenceEqual(layers))
        {
            if (_activeWaterfallLayer == activeLayer) return;
        }
        else
        {
            _overlay = layers;
            _waterfallProjection = null;
            bool align = layers.Length > 0 && (layers[0].Data.IsRetest || layers[0].Data.Order == ScatterOrder.ValueDescending);
            if (align != _waterfall.AlignChips)
            {
                _waterfall.AlignChips = align;
                _waterfall.Reset(this);
            }
            if (!HasOverlay)
            {
                _waterfallImages.Clear();
                _waterfall.Reset(this);
            }
            else
                foreach (var removed in _waterfallImages.Keys.Where(layer => !layers.Contains(layer)).ToArray())
                    _waterfallImages.Remove(removed);
            _scaleX = 1; _offsetX = 0;
            UpdatePlotRanges();
        }
        _activeWaterfallLayer = activeLayer;
        _hover = null;
        UpdateInteractionHelp();
        CancelRightGesture();
        InvalidateArrange();
        InvalidatePlot();
        _overlayLayer.InvalidateVisual();
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (ScatterPlotControl)d;
        if (c._batch != 0) return;
        c.RebuildPointCache();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _overlayLayer;

    protected override bool HasPlotContent => _pointCount > 0;

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
        => new PointHitTestResult(this, hitTestParameters.HitPoint);

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        _overlayLayer.Measure(new Size(Math.Max(0, w), Math.Max(0, h)));
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        const double left = ChartAxis.PlotLeft, right = ChartAxis.PlotRight, bottom = ChartAxis.PlotBottom;
        double top = HasOverlay ? 49 : string.IsNullOrWhiteSpace(Title) ? 32 : Math.Max(32, ChartAxis.HeadingFontSize(finalSize) + 15);
        double nextW = Math.Max(0, finalSize.Width - left - right);
        double nextH = Math.Max(0, finalSize.Height - top - bottom);
        bool sizeChanged = _plotW != nextW || _plotH != nextH;
        if (_plotW > 0) _offsetX *= nextW / _plotW;
        if (_plotH > 0) _offsetY *= nextH / _plotH;
        _left = left;
        _top = top;
        _plotW = nextW;
        _plotH = nextH;
        _hasPlot = _plotW >= 20 && _plotH >= 20 && _pointCount > 0;
        _overlayLayer.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        if (sizeChanged)
        {
            CancelRightGesture();
            InvalidateVisual();
            _overlayLayer.InvalidateVisual();
        }
        return finalSize;
    }

    private void ResetZoom()
    {
        _scaleX = 1; _offsetX = 0;
        if (!IsYAxisLocked) UpdateVerticalRange();
        InvalidatePlot();
        _overlayLayer.InvalidateVisual();
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        CancelRightGesture();
        Point mouse = e.GetPosition(this);
        if (HasOverlay)
        {
            if (_waterfallProjection is not { } projection) return;
            Point face = projection.Unproject(mouse, Math.Max(0, _activeWaterfallLayer));
            mouse = projection.Face.Contains(face)
                ? new Point(face.X + _left, face.Y + _top)
                : new Point(_left + _plotW / 2, _top + _plotH / 2);
        }
        if (_pointCount == 0 || !IsInPlot(mouse)) return;
        ZoomAt(mouse, e.Delta);
        e.Handled = true;
    }

    private void ZoomAt(Point mouse, int delta)
    {
        double nextScale = Math.Clamp(_scaleX * (delta > 0 ? 1.15 : 1.0 / 1.15), 0.001, 100000);
        double zoomFactor = nextScale / _scaleX;

        _offsetX = mouse.X - _left - (mouse.X - _left - _offsetX) * zoomFactor;
        if (!IsYAxisLocked)
        {
            double nextScaleY = Math.Clamp(_scaleY * zoomFactor, 0.001, 100000);
            double originY = _top + _plotH;
            _offsetY = DualAxis ? 0 : originY - mouse.Y - (originY - mouse.Y - _offsetY) * (nextScaleY / _scaleY);
            _scaleY = nextScaleY;
        }
        _scaleX = nextScale;
        _hover = mouse;
        InvalidatePlot();
        _overlayLayer.InvalidateVisual();
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelRightGesture();
        if (e.ClickCount >= 2)
        {
            ResetZoom();
            _dragStart = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        _dragStart = e.GetPosition(this);
        CaptureMouse();
    }

    private void OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (StartRightGesture(e.GetPosition(this))) e.Handled = true;
    }

    private bool StartRightGesture(Point start)
    {
        CancelRightGesture();
        _dragStart = null;
        if (HasOverlay)
        {
            if (_activeWaterfallLayer < 0 || !_waterfallProjection.HasValue) return false;
            start = ActiveFacePoint(start);
        }
        if (!IsInPlot(start)) return false;
        Focus();
        _rightStart = _rightPosition = start;
        if (CaptureMouse()) BeginBoxSelection();
        else CancelRightGesture();
        return true;
    }

    private void BeginBoxSelection()
    {
        if (!_rightStart.HasValue || !_hasPlot) return;
        _selecting = true;
        _hover = null;
        _overlayLayer.InvalidateVisual();
    }

    private Rect SelectionRectangle()
    {
        Point Clamp(Point p) => new(Math.Clamp(p.X, _left, _left + _plotW), Math.Clamp(p.Y, _top, _top + _plotH));
        return _rightStart is Point start ? new Rect(Clamp(start), Clamp(_rightPosition)) : Rect.Empty;
    }

    private void CancelRightGesture()
    {
        bool release = _rightStart.HasValue;
        _rightStart = null;
        _selecting = false;
        if (release && IsMouseCaptured) ReleaseMouseCapture();
        _overlayLayer.InvalidateVisual();
    }

    private void CompleteRightGesture(Point end)
    {
        if (_rightStart is not Point start) return;
        _rightPosition = HasOverlay ? ActiveFacePoint(end) : end;
        var rectangle = SelectionRectangle();
        bool select = _selecting;
        long revision = _markRevision;
        var series = _series;
        CancelRightGesture();
        // Releasing capture can reenter ClearChipMarks, SetSeries or Unloaded.
        // Never commit a selection that was cleared/replaced during that event.
        if (revision != _markRevision || !ReferenceEquals(series, _series)) return;
        if (select)
        {
            if (rectangle.Width < 2 || rectangle.Height < 2) return;
            if (TryScreenToData(rectangle.TopLeft, out double x1, out double y1) &&
                TryScreenToData(rectangle.BottomRight, out double x2, out double y2) &&
                _chipMarks.AddRectangle(series, x1, x2, y1, y2))
            {
                _markedPoints = _chipMarks.CreateMask(series);
                _waterfallImages.Clear();
                InvalidatePlot();
                ChipMarksChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_rightStart.HasValue) return;
        CompleteRightGesture(e.GetPosition(this));
        e.Handled = true;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        if (!_rightStart.HasValue && IsMouseCaptured)
            ReleaseMouseCapture();
        _overlayLayer.InvalidateVisual();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (IsMouseCaptured) return;
        _hoverTimer.Stop();
        _hover = null;
        _overlayLayer.InvalidateVisual();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        Point current = e.GetPosition(this);
        if (_rightStart.HasValue)
        {
            if (e.RightButton != MouseButtonState.Pressed) { CancelRightGesture(); return; }
            _rightPosition = HasOverlay ? ActiveFacePoint(current) : current;
            if (_selecting && !_hoverTimer.IsEnabled) _hoverTimer.Start();
            e.Handled = true;
        }
        else if (_dragStart.HasValue && e.LeftButton == MouseButtonState.Pressed)
        {
            _hover = current;
            _offsetX += current.X - _dragStart.Value.X;
            if (!IsYAxisLocked && !DualAxis) _offsetY -= current.Y - _dragStart.Value.Y;
            _dragStart = current;
            InvalidatePlot();
            _overlayLayer.InvalidateVisual();
        }
        else if (!HasOverlay) QueueHover(current);
    }

    private void QueueHover(Point point)
    {
        if (_hover == point) return;
        _hover = point;
        if (!_hoverTimer.IsEnabled) _hoverTimer.Start();
    }

    private bool IsInPlot(Point p)
        => _hasPlot && p.X >= _left && p.X <= _left + _plotW && p.Y >= _top && p.Y <= _top + _plotH;

    private double MapX(double dataX)
    {
        double norm = (_dataMaxX == _dataMinX) ? 0.5 : (dataX - _dataMinX) / (_dataMaxX - _dataMinX);
        return _left + norm * _plotW * _scaleX + _offsetX;
    }

    private double MapY(double dataY)
    {
        if (DualAxis) return _top + LayerAxis(Math.Max(0, _activeWaterfallLayer)).Offset(dataY, _plotH);
        double norm = (_dataMaxY == _dataMinY) ? 0.5 : (dataY - _dataMinY) / (_dataMaxY - _dataMinY);
        return _top + _plotH - (norm * _plotH * _scaleY + _offsetY);
    }

    private bool TryScreenToData(Point screen, out double dataX, out double dataY)
    {
        dataX = dataY = 0;
        if (!_hasPlot || _plotW < 1 || _plotH < 1) return false;

        double normX = (screen.X - _left - _offsetX) / (_plotW * _scaleX);
        double normY = (_top + _plotH - screen.Y - _offsetY) / (_plotH * _scaleY);
        dataX = _dataMinX + normX * (_dataMaxX - _dataMinX);
        dataY = DualAxis
            ? LayerAxis(Math.Max(0, _activeWaterfallLayer)).ValueAt(1 - 2 * (screen.Y - _top) / _plotH)
            : _dataMinY + normY * (_dataMaxY - _dataMinY);
        return true;
    }

    private void GetVisibleRange(out double minX, out double maxX, out double minY, out double maxY)
    {
        TryScreenToData(new Point(_left, _top + _plotH), out minX, out minY);
        TryScreenToData(new Point(_left + _plotW, _top), out maxX, out maxY);
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minY > maxY) (minY, maxY) = (maxY, minY);
        if (Math.Abs(maxX - minX) < 1e-15) { minX -= 1; maxX += 1; }
        if (!DualAxis && Math.Abs(maxY - minY) < 1e-15) { minY -= 1; maxY += 1; }
    }

    private void RebuildPointCache()
    {
        var values = Values;
        ApplySeries(values == null ? ScatterSeries.Empty : ScatterSeries.Build(
            values as IReadOnlyList<TestValue> ?? values.ToArray(), Lsl, Usl, trackChips: true));
    }

    private void ApplySeries(ScatterSeries series)
    {
        Mean = Sigma = null;
        _markRevision++;
        CancelRightGesture();
        _series = series;
        _markedPoints = _chipMarks.CreateMask(series);
        _groupLabels = Array.Empty<FormattedText>();
        _hoverTimer.Stop();
        _hover = null;
        _dragStart = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        _scaleX = 1;
        _offsetX = 0;
        UpdatePlotRanges();
        UpdateInteractionHelp();
        InvalidatePlot();
        _overlayLayer.InvalidateVisual();
    }

    private void UpdatePlotRanges()
    {
        _pointCount = HasOverlay ? Math.Max(_series.SampleCount, _overlay.Max(layer => layer.Data.SampleCount)) : _series.SampleCount;
        if (_pointCount == 0) ReleaseRasterBuffers();
        bool centered = HasOverlay || _pointCount == 1 || _series.Order != ScatterOrder.SerialNumber;
        _dataMinX = centered ? .5 : 1;
        _dataMaxX = centered ? _pointCount + .5 : _pointCount;
        UpdateVerticalRange();
        _hasPlot = _plotW >= 20 && _plotH >= 20 && _pointCount > 0;
    }

    private void UpdateInteractionHelp() => AutomationProperties.SetHelpText(this,
        HasOverlay ? (DualAxis ? "双纵轴 · 中位数对齐 · 滚轮缩放" : _waterfall.Flat ? "二维同轴堆叠 · 滚轮缩放" : PlotWaterfall.Controls) + " · 右键框选当前测项" : "横轴：" + HorizontalAxisTitle +
        (_series.Order is ScatterOrder.Site or ScatterOrder.Wafer ? "分组，组内按 SN 排序；" : "（从 1 开始）；") +
        "纵轴：测量值。绘制视野内全部有效测量点，不抽样、不聚合。" + InteractionHelp);

    protected override void DrawPlot(DrawingContext dc)
    {
        _renderCount++;

        double w = ActualWidth;
        double h = ActualHeight;
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, Math.Max(0, w), Math.Max(0, h)));
        if (HasOverlay) { DrawWaterfall(dc); return; }

        if (w >= 180 && h >= 120)
        {
            string valueTitle = ChartAxis.ValueTitle(Unit);
            double captionWidth = Math.Min(140, (w - 32) / 3);
            ChartAxis.DrawTitle(dc, this, valueTitle, new Rect(8, 3, captionWidth, 24));
            double captionEnd = 8 + Math.Min(captionWidth, ChartAxis.Text(this, valueTitle).Width);
            ChartAxis.DrawHeading(dc, this, Title, captionEnd + 12, w - ChartAxis.PlotRight);
            var axisTitle = ChartAxis.Text(this, HorizontalAxisTitle);
            ChartAxis.DrawTitle(dc, this, HorizontalAxisTitle,
                new Rect(Math.Max(4, (_left + w - ChartAxis.PlotRight - axisTitle.Width) / 2),
                    _top + _plotH + ChartAxis.AxisTitleGap, axisTitle.Width + 2, 17));
        }

        if (w < 40 || h < 40 || !_hasPlot)
            return;

        var plotRect = new Rect(_left, _top, _plotW, _plotH);
        GetVisibleRange(out double visMinX, out double visMaxX, out double visMinY, out double visMaxY);

        var yTicks = ChartAxis.Ticks(visMinY, visMaxY, Math.Max(3, (int)(_plotH / 32)));
        bool grouped = _series.Order is ScatterOrder.Site or ScatterOrder.Wafer;
        var xTicks = grouped ? Array.Empty<double>() :
            ChartAxis.Ticks(visMinX, visMaxX, Math.Max(1, (int)(_plotW / 85)), integers: true);
        double yStep = yTicks.Count > 1 ? yTicks[1] - yTicks[0] : visMaxY - visMinY;

        dc.PushClip(new RectangleGeometry(plotRect));

        foreach (var tick in yTicks)
        {
            double y = MapY(tick);
            dc.DrawLine(GridPen, new Point(_left, y), new Point(_left + _plotW, y));
        }

        foreach (var tick in xTicks)
        {
            double x = MapX(tick);
            dc.DrawLine(GridPen, new Point(x, _top), new Point(x, _top + _plotH));
        }
        if (grouped) DrawGroupBoundaries(dc, visMinX, visMaxX);

        void ReferenceLine(bool show, double? value, Pen pen)
        {
            if (!show || value is not double v || !double.IsFinite(v) || v < visMinY || v > visMaxY) return;
            double y = MapY(v);
            dc.DrawLine(pen, new Point(_left, y), new Point(_left + _plotW, y));
        }
        ReferenceLine(ShowLsl, Lsl, RedPen);
        ReferenceLine(ShowUsl, Usl, RedPen);
        ReferenceLine(ShowMean, Mean, MeanPen);
        if (ShowThreeSigma && Mean.HasValue && Sigma.HasValue)
        {
            ReferenceLine(true, Mean - 3 * Sigma, SigmaPen);
            ReferenceLine(true, Mean + 3 * Sigma, SigmaPen);
        }

        RenderPointsBitmap(dc, plotRect, visMinX, visMaxX);
        dc.Pop();

        ChartAxis.DrawAxes(dc, AxisPen, plotRect);

        foreach (var tick in yTicks)
        {
            double y = MapY(tick);
            if (y < _top - 2 || y > _top + _plotH + 2) continue;
            dc.DrawLine(AxisPen, new Point(_left - 4, y), new Point(_left, y));
            var ft = ChartAxis.Text(this, ChartAxis.Format(tick, yStep));
            dc.DrawText(ft, new Point(_left - 6 - ft.Width, y - ft.Height / 2));
        }

        double lastLabelRight = double.NegativeInfinity;
        foreach (var tick in xTicks)
        {
            double x = MapX(tick);
            if (x < _left - 2 || x > _left + _plotW + 2) continue;
            dc.DrawLine(AxisPen, new Point(x, _top + _plotH), new Point(x, _top + _plotH + 4));
            var ft = ChartAxis.Text(this, ChartAxis.Format(tick));
            double tx = Math.Clamp(x - ft.Width / 2, 2, Math.Max(2, w - ft.Width - 2));
            if (tx < lastLabelRight + 8) continue;
            dc.DrawText(ft, new Point(tx, _top + _plotH + ChartAxis.TickLabelGap));
            lastLabelRight = tx + ft.Width;
        }
        if (grouped) DrawGroupLabels(dc, visMinX, visMaxX);
    }

    private void EnsureStamp(double dpi)
    {
        if (_stampDpi == dpi && _stampOffsets.Length > 0) return;
        _stampDpi = dpi;
        _stampOffsets = ScatterRaster.CrossOffsets(dpi, out _stampRadius);
    }

    private void RenderPointsBitmap(DrawingContext dc, Rect plotRect, double visMinX, double visMaxX)
    {
        var markedPoints = _markedPoints;
        if (_pointCount == 0 || _plotW < 1 || _plotH < 1) return;

        // Offscreen report export renders at 144 DPI (1.5x); match it so exported scatter plots stay crisp.
        double renderDpi = PresentationSource.FromVisual(this) == null ? Math.Max(1.5, Dpi) : Dpi;
        double targetW = _plotW * renderDpi, targetH = _plotH * renderDpi;
        double bitmapScale = Math.Min(1, Math.Sqrt(MaxRasterPixels / (targetW * targetH)));
        bitmapScale = Math.Min(bitmapScale, Math.Min(8192 / targetW, 8192 / targetH));
        int bmpW = Math.Clamp((int)Math.Round(targetW * bitmapScale), 1, 8192);
        int bmpH = Math.Min(Math.Clamp((int)Math.Round(targetH * bitmapScale), 1, 8192), MaxRasterPixels / bmpW);
        int pixelCount = bmpW * bmpH;

        if (_pointBitmap == null || _pointBitmap.PixelWidth != bmpW || _pointBitmap.PixelHeight != bmpH || _pointBitmapDpi != renderDpi)
        {
            _pointBitmap = new WriteableBitmap(bmpW, bmpH, 96.0 * renderDpi, 96.0 * renderDpi, PixelFormats.Pbgra32, null);
            _pointBitmapDpi = renderDpi;
        }
        // Grow geometrically during a drag; release a much larger old allocation after shrinking.
        if (_pixelBuffer.Length < pixelCount || _pixelBuffer.Length > Math.Max(65536L, (long)pixelCount * 4))
        {
            int capacity = _pixelBuffer.Length < pixelCount
                ? Math.Min(MaxRasterPixels, Math.Max(pixelCount, Math.Max(65536, _pixelBuffer.Length * 2)))
                : Math.Max(65536, pixelCount);
            _pixelBuffer = new uint[capacity];
            _occupancy = new byte[capacity];
        }

        Array.Clear(_pixelBuffer, 0, pixelCount);
        Array.Clear(_occupancy, 0, pixelCount);
        EnsureStamp(bitmapScale < 1 ? Math.Min(bmpW / _plotW, bmpH / _plotH) : renderDpi);

        RasterizePoints(_series, _pixelBuffer, _occupancy, markedPoints, null, bmpW, bmpH, visMinX, visMaxX);
        _pointBitmap.WritePixels(new Int32Rect(0, 0, bmpW, bmpH), _pixelBuffer, bmpW * sizeof(uint), 0);
        dc.DrawImage(_pointBitmap, plotRect);
    }

    private void RasterizePoints(ScatterSeries series, uint[] pixels, byte[]? coverage, bool[] markedPoints,
        Color? traceColor, int bmpW, int bmpH, double visMinX, double visMaxX, CenteredAxis? axis = null)
    {
        double pxPerDipX = bmpW / _plotW;
        double pxPerDipY = bmpH / _plotH;

        double scaleX, biasX;
        if (_dataMaxX == _dataMinX)
        {
            scaleX = 0;
            biasX = (0.5 * _plotW * _scaleX + _offsetX) * pxPerDipX;
        }
        else
        {
            double invSpanX = 1.0 / (_dataMaxX - _dataMinX);
            scaleX = (_plotW * _scaleX * invSpanX) * pxPerDipX;
            biasX = (_offsetX - _dataMinX * _plotW * _scaleX * invSpanX) * pxPerDipX;
        }

        double scaleY, biasY;
        if (axis is { } centered)
        {
            scaleY = -0.5 * bmpH / centered.Radius;
            biasY = 0.5 * bmpH;
        }
        else if (_dataMaxY == _dataMinY)
        {
            scaleY = 0;
            biasY = (_plotH - (0.5 * _plotH * _scaleY + _offsetY)) * pxPerDipY;
        }
        else
        {
            double invSpanY = 1.0 / (_dataMaxY - _dataMinY);
            scaleY = -(_plotH * _scaleY * invSpanY) * pxPerDipY;
            biasY = (_plotH - _offsetY + _dataMinY * _plotH * _scaleY * invSpanY) * pxPerDipY;
        }

        uint? color = traceColor is Color tint ? ScatterRaster.Premultiply(tint.R, tint.G, tint.B, axis.HasValue ? 224 : 172) : null;
        if (ShowConnections)
            ScatterRaster.DrawConnections(pixels, bmpW, bmpH, series, visMinX, visMaxX, scaleX, biasX, scaleY, biasY,
                traceColor is Color line ? ScatterRaster.Premultiply(line.R, line.G, line.B, axis.HasValue ? 145 : 76) : _palette.Connection, axis?.Median ?? 0);
        ScatterRaster.DrawPoints(pixels, coverage, bmpW, bmpH, series, visMinX, visMaxX,
            scaleX, biasX, scaleY, biasY, _stampRadius, _stampOffsets, markedPoints, color, _palette, axis?.Median ?? 0);
    }

    private void DrawGroupBoundaries(DrawingContext dc, double min, double max)
    {
        var groups = _series.Groups;
        for (int i = ScatterSeries.LowerBoundGroup(groups, min); i < groups.Length && groups[i].StartIndex - 0.5 <= max; i++)
        {
            double x = MapX(groups[i].StartIndex - 0.5);
            dc.DrawLine(GroupPen, new Point(x, _top), new Point(x, _top + _plotH));
        }
        if (groups.Length > 0)
        {
            double x = MapX(groups[^1].EndIndex + 0.5);
            dc.DrawLine(GroupPen, new Point(x, _top), new Point(x, _top + _plotH));
        }
    }

    private void DrawGroupLabels(DrawingContext dc, double min, double max)
    {
        var groups = _series.Groups;
        if (_groupLabels.Length != groups.Length || _groupLabelDpi != Dpi)
        {
            _groupLabels = groups.Select(g => ChartAxis.Text(this,
                _series.Order == ScatterOrder.Site ? "Site " + g.Name : g.Name)).ToArray();
            _groupLabelDpi = Dpi;
        }
        for (int i = ScatterSeries.LowerBoundGroup(groups, min); i < groups.Length && groups[i].StartIndex - 0.5 <= max; i++)
        {
            double boundary = MapX(groups[i].StartIndex - 0.5);
            if (boundary >= _left && boundary <= _left + _plotW)
                dc.DrawLine(GroupPen, new Point(boundary, _top + _plotH), new Point(boundary, _top + _plotH + 4));
            double left = Math.Max(_left, boundary);
            double right = Math.Min(_left + _plotW, MapX(groups[i].EndIndex + 0.5));
            if (right - left <= 2) continue;
            var label = _groupLabels[i];
            double scale = Math.Min(1, Math.Max(1, right - left - 8) / Math.Max(1, label.WidthIncludingTrailingWhitespace));
            double x = (left + right - label.WidthIncludingTrailingWhitespace * scale) / 2;
            double y = _top + _plotH + 6 + (16 - label.Height * scale) / 2;
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.DrawText(label, new Point());
            dc.Pop(); dc.Pop();
        }
        if (groups.Length > 0)
        {
            double boundary = MapX(groups[^1].EndIndex + 0.5);
            if (boundary >= _left && boundary <= _left + _plotW)
                dc.DrawLine(GroupPen, new Point(boundary, _top + _plotH), new Point(boundary, _top + _plotH + 4));
        }
    }

    private sealed class OverlayLayer : FrameworkElement
    {
        private readonly ScatterPlotControl _owner;

        public OverlayLayer(ScatterPlotControl owner) => _owner = owner;

        protected override void OnRender(DrawingContext dc)
        {
            var o = _owner;
            if (o.IsResizePreview) return;
            if (o._selecting)
            {
                Rect selected = o.SelectionRectangle();
                if (o.HasOverlay && o._waterfallProjection is { } scene)
                {
                    selected.Offset(-o._left, -o._top);
                    dc.PushTransform(new MatrixTransform(scene.Layer(o._activeWaterfallLayer)));
                    dc.DrawRectangle(o._selectionFill, o._selectionPen, selected);
                    dc.Pop();
                }
                else dc.DrawRectangle(o._selectionFill, o._selectionPen, selected);
                return;
            }
            if (o.HasOverlay) return;
            if (o._hover is not Point hp || !o.IsInPlot(hp))
                return;

            dc.PushClip(new RectangleGeometry(new Rect(o._left, o._top, o._plotW, o._plotH)));
            dc.DrawLine(CrossPen, new Point(o._left, hp.Y), new Point(o._left + o._plotW, hp.Y));
            dc.DrawLine(CrossPen, new Point(hp.X, o._top), new Point(hp.X, o._top + o._plotH));
            dc.Pop();

            if (!o.TryScreenToData(hp, out double dx, out double dy))
                return;

            string groupText = "";
            int group = ScatterSeries.LowerBoundGroup(o._series.Groups, dx);
            if (group < o._series.Groups.Length && dx >= o._series.Groups[group].StartIndex - 0.5)
                groupText = o.HorizontalAxisTitle + " " + o._series.Groups[group].Name + "\n";
            string label = groupText + $"序号≈{dx:G5}  测量值={dy:G6} {o.Unit}\n" +
                (o.IsYAxisLocked ? "纵轴已锁定 · 横向缩放/拖拽 · 双击重置横轴" : InteractionHelp);
            var ft = new FormattedText(label, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, UiTypeface, 11, Brushes.Black, o.Dpi)
            {
                MaxTextWidth = Math.Max(1, ActualWidth - 18)
            };

            double w = ActualWidth;
            double h = ActualHeight;
            double boxW = ft.Width + 10;
            double boxH = ft.Height + 6;
            double lx = hp.X + 12;
            double ly = hp.Y + 12;
            if (lx + boxW > w - 4) lx = hp.X - boxW - 8;
            if (ly + boxH > h - 4) ly = hp.Y - boxH - 8;
            lx = Math.Clamp(lx, 4, Math.Max(4, w - boxW - 4));
            ly = Math.Clamp(ly, 4, Math.Max(4, h - boxH - 4));

            dc.DrawRectangle(LabelBg, LabelBorder, new Rect(lx, ly, boxW, boxH));
            dc.DrawText(ft, new Point(lx + 5, ly + 3));
        }
    }
}
