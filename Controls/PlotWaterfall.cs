using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SemiconductorCsvAnalyzer.Controls;

internal sealed class WaterfallCamera
{
    private const double DefaultYaw = 34, DefaultPitch = 27;
    private double _yaw = DefaultYaw, _pitch = DefaultPitch;
    private Point? _pointer;
    internal bool Flat { get; set; }
    internal bool AlignChips { get; set; }

    internal void Attach(FrameworkElement owner, Func<bool> isEnabled)
    {
        owner.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (Flat || !isEnabled()) return;
            e.Handled = true;
            if (e.ClickCount >= 2) Reset(owner);
            else if (owner.CaptureMouse())
            {
                _pointer = e.GetPosition(owner);
                RenderOptions.SetBitmapScalingMode(owner, BitmapScalingMode.Linear);
            }
        };
        owner.PreviewMouseMove += (_, e) =>
        {
            if (_pointer is not Point previous) return;
            if (e.LeftButton != MouseButtonState.Pressed) { owner.ReleaseMouseCapture(); return; }
            Point current = e.GetPosition(owner);
            _pointer = current;
            Rotate(current - previous);
            owner.InvalidateVisual();
            e.Handled = true;
        };
        owner.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_pointer is not Point previous) return;
            Rotate(e.GetPosition(owner) - previous);
            owner.ReleaseMouseCapture();
            e.Handled = true;
        };
        owner.LostMouseCapture += (_, _) =>
        {
            if (!_pointer.HasValue) return;
            _pointer = null;
            RenderOptions.SetBitmapScalingMode(owner, BitmapScalingMode.HighQuality);
            owner.InvalidateVisual();
        };
    }

    internal void Reset(FrameworkElement owner)
    {
        if (_pointer.HasValue) owner.ReleaseMouseCapture();
        (_yaw, _pitch) = (AlignChips ? 0 : DefaultYaw, DefaultPitch);
        owner.ClearValue(RenderOptions.BitmapScalingModeProperty);
        owner.InvalidateVisual();
    }

    internal void Rotate(Vector delta)
    {
        _yaw = Math.Clamp(_yaw + delta.X * .36, -76, 76);
        _pitch = Math.Clamp(_pitch - delta.Y * .32, 8, 62);
    }

    internal WaterfallProjection Project(Rect bounds, Size face, int count)
    {
        if (Flat)
            return new(new Rect(new Point(), face), new Matrix(bounds.Width / face.Width, 0, 0,
                bounds.Height / face.Height, bounds.Left, bounds.Top), default, Flat: true);
        double yaw = _yaw * Math.PI / 180, pitch = _pitch * Math.PI / 180;
        double depth = count <= 1 ? 0 : Math.Min(62 + (count - 1) * 38, Math.Min(bounds.Width * .47, Math.Max(100, bounds.Height * .78)));
        var x = new Vector(face.Width * Math.Cos(yaw), face.Height * Math.Sin(yaw) * Math.Sin(pitch) * .82);
        var y = new Vector(0, face.Height * Math.Cos(pitch));
        var z = new Vector(depth * Math.Sin(yaw), -depth * Math.Cos(yaw) * Math.Sin(pitch));
        double left = Math.Min(0, z.X), right = x.X + Math.Max(0, z.X);
        double top = Math.Min(0, x.Y) + z.Y, bottom = Math.Max(0, x.Y) + y.Y;
        double sx = Math.Min(1, bounds.Width / (right - left)), sy = Math.Min(1, bounds.Height / (bottom - top));
        double startX = bounds.X + (bounds.Width - (right + left) * sx) / 2;
        double startY = bounds.Y + (bounds.Height - (bottom + top) * sy) / 2;
        var front = new Matrix(x.X * sx / face.Width, x.Y * sy / face.Width, 0, y.Y * sy / face.Height, startX, startY);
        return new WaterfallProjection(new Rect(new Point(), face), front,
            new Vector(z.X * sx, z.Y * sy) / Math.Max(1, count - 1));
    }
}

internal readonly record struct WaterfallProjection(Rect Face, Matrix Front, Vector Step, bool Flat = false)
{
    internal Matrix Layer(int index)
    {
        var matrix = Front;
        matrix.Translate(index * Step.X, index * Step.Y);
        return matrix;
    }

    internal Point Project(Point local, int index) => Layer(index).Transform(local);
    internal Point Unproject(Point screen, int index)
    {
        var matrix = Layer(index);
        matrix.Invert();
        return matrix.Transform(screen);
    }
}

internal static class PlotWaterfall
{
    internal const string Controls = "左键拖动旋转 · 滚轮缩放 · 双击恢复视角";
    private static readonly Pen Grid = MakePen(Color.FromArgb(126, 162, 165, 170), .85);
    private static readonly Pen LayerGrid = MakePen(Color.FromArgb(80, 162, 165, 170), .75);
    private static readonly Pen Edge = MakePen(Color.FromRgb(101, 116, 134), 1.15);
    private static readonly Pen Midline = MakePen(Color.FromRgb(102, 119, 142), 1.2);
    private static readonly Pen Cumulative = MakePen(Color.FromRgb(124, 58, 175), .8);
    private static readonly Brush Floor = Brushes.AliceBlue;

    private static Pen MakePen(Color color, double width)
    {
        var pen = new Pen(new SolidColorBrush(color), width);
        pen.Freeze();
        return pen;
    }

    internal static void Draw<T>(DrawingContext dc, FrameworkElement owner, Size size, WaterfallProjection scene,
        IReadOnlyList<PlotOverlay<T>> layers, string heading, string xTitle, string yTitle,
        (double Offset, string Label)[] xTicks, (double Offset, string Label)[] yTicks,
        Action<DrawingContext, int> drawLayer, bool cumulative = false, int activeLayer = -1, string[]? rightLabels = null)
    {
        var face = scene.Face;
        int back = scene.Flat ? 0 : layers.Count - 1;
        Point At(double x, double y, int layer = 0) => scene.Project(new Point(x, y), layer);
        Point left = At(0, face.Height), right = At(face.Width, face.Height);
        Point backLeft = At(0, face.Height, back), backRight = At(face.Width, face.Height, back);
        if (back > 0)
        {
            var floor = new StreamGeometry();
            using (var path = floor.Open())
            {
                path.BeginFigure(left, true, true);
                path.LineTo(right, true, false);
                path.LineTo(backRight, true, false);
                path.LineTo(backLeft, true, false);
            }
            dc.DrawGeometry(Floor, Grid, floor);
        }

        for (int i = back; i >= 0; i--)
        {
            var pen = i == back ? Grid : LayerGrid;
            foreach (var tick in xTicks)
                dc.DrawLine(pen, At(tick.Offset, 0, i), At(tick.Offset, face.Height, i));
            for (int t = 0; t < yTicks.Length; t++)
            {
                var y = yTicks[t].Offset;
                dc.DrawLine(rightLabels != null && t == yTicks.Length / 2 ? Midline : pen, At(0, y, i), At(face.Width, y, i));
            }
        }
        if (back > 0)
        {
            foreach (var tick in xTicks)
                dc.DrawLine(Grid, At(tick.Offset, face.Height), At(tick.Offset, face.Height, back));
            dc.DrawLine(Grid, backLeft, At(0, 0, back));
            dc.DrawLine(Grid, backRight, At(face.Width, 0, back));

            // Extend the Y ticks along depth on the side visible from the current angle.
            double side = scene.Step.X < 0 ? 0 : face.Width;
            if (Math.Abs(scene.Step.X * back) >= 1)
            {
                dc.DrawLine(Grid, At(side, 0), At(side, 0, back));
                foreach (var tick in yTicks)
                    dc.DrawLine(Grid, At(side, tick.Offset), At(side, tick.Offset, back));
                for (int i = 1; i < back; i++)
                    dc.DrawLine(LayerGrid, At(side, 0, i), At(side, face.Height, i));
            }
        }

        var clip = new RectangleGeometry(face);
        clip.Freeze();
        // On one plane the active measurement must not disappear under earlier layers.
        for (int index = layers.Count - 1; index >= 0; index--)
        {
            int i = scene.Flat && index <= activeLayer ? (index == 0 ? activeLayer : index - 1) : index;
            dc.PushTransform(new MatrixTransform(scene.Layer(i)));
            dc.PushClip(clip);
            drawLayer(dc, i);
            dc.Pop();
            dc.Pop();
            if (scene.Flat) continue;
            var color = layers[i].Color;
            var ink = MakePen(Color.FromArgb(160, color.R, color.G, color.B), i == 0 ? 1.5 : 1);
            dc.DrawLine(ink, At(0, face.Height, i), At(face.Width, face.Height, i));
        }

        if (rightLabels == null) dc.DrawLine(Edge, At(0, 0), left);
        if (scene.Flat) dc.DrawLine(Edge, left, right);
        if (back > 0) dc.DrawLine(Edge, right, backRight);
        var xLabelsRight = double.NegativeInfinity;
        foreach (var tick in xTicks)
        {
            Point p = At(tick.Offset, face.Height);
            dc.DrawLine(Edge, p, p + new Vector(0, 4));
            var label = ChartAxis.Text(owner, tick.Label, 10);
            double x = p.X - label.Width / 2;
            if (x < xLabelsRight + 6) continue;
            dc.DrawText(label, new Point(x, p.Y + 6));
            xLabelsRight = x + label.Width;
        }
        if (rightLabels != null)
        {
            DrawMedianAxes(dc, owner, scene, layers, activeLayer, yTicks, rightLabels);
        }
        else
        {
            double lastYLabel = double.PositiveInfinity;
            foreach (var tick in yTicks.OrderByDescending(tick => tick.Offset))
            {
                Point p = At(0, tick.Offset);
                dc.DrawLine(Edge, p, p + new Vector(-4, 0));
                if (lastYLabel - p.Y < 14) continue;
                var label = ChartAxis.Text(owner, tick.Label, 10);
                dc.DrawText(label, new Point(Math.Max(1, p.X - label.Width - 7), p.Y - label.Height / 2));
                lastYLabel = p.Y;
            }
            ChartAxis.DrawTitle(dc, owner, yTitle, new Rect(8, 3, Math.Min(180, size.Width / 3), 20));
            ChartAxis.DrawHeading(dc, owner, heading, Math.Min(195, size.Width / 3 + 13), size.Width - 14);
            PlotOverlay.DrawLegend(dc, owner, layers, 38, size.Width - 24, 24);
        }
        if (cumulative)
        {
            dc.DrawLine(Cumulative, right, At(face.Width, 0));
            foreach (int value in new[] { 0, 50, 100 })
            {
                Point p = At(face.Width, (1 - value / 100d) * face.Height);
                dc.DrawLine(Cumulative, p, p + new Vector(4, 0));
                dc.DrawText(ChartAxis.Text(owner, value + "%", 10, Cumulative.Brush), p + new Vector(6, -7));
            }
        }
        var title = ChartAxis.Text(owner, xTitle);
        dc.DrawText(title, new Point((size.Width - title.Width) / 2, size.Height - 19));
    }

    private static void DrawMedianAxes<T>(DrawingContext dc, FrameworkElement owner, WaterfallProjection scene,
        IReadOnlyList<PlotOverlay<T>> layers, int activeLayer, (double Offset, string Label)[] yTicks, string[] rightLabels)
    {
        var size = owner.RenderSize;
        double top = scene.Project(new Point(), 0).Y;
        var left = scene.Project(scene.Face.BottomLeft, 0);
        var right = scene.Project(scene.Face.BottomRight, 0);
        DrawSide(0, left.X, -1, "左轴");
        DrawSide(1, right.X, 1, "右轴");
        void DrawSide(int index, double x, int direction, string side)
        {
            var layer = layers[index];
            var pen = MakePen(layer.Color, 1.25);
            dc.DrawLine(pen, new Point(x, left.Y), new Point(x, top));
            double space = (index == 0 ? x : size.Width - x) - 9;
            for (int t = 0; t < yTicks.Length; t++)
            {
                bool middle = t == yTicks.Length / 2;
                if (!middle && left.Y - top < 38) continue;
                double y = scene.Project(new Point(0, yTicks[t].Offset), 0).Y;
                dc.DrawLine(pen, new Point(x, y), new Point(x + direction * 4, y));
                var label = ChartAxis.Text(owner, index == 0 ? yTicks[t].Label : rightLabels[t], middle ? 11 : 10, pen.Brush);
                double scale = Math.Min(1, space / label.Width);
                double start = index == 0 ? x - 7 - label.Width * scale : x + 7;
                if (middle) dc.DrawRoundedRectangle(pen.Brush, null, new Rect(start - 3, y - 9, label.Width * scale + 6, 18), 3, 3);
                if (middle) label.SetForegroundBrush(Brushes.White);
                dc.PushTransform(new MatrixTransform(scale, 0, 0, 1, start, y - label.Height / 2));
                dc.DrawText(label, new Point());
                dc.Pop();
            }
            string unit = string.IsNullOrWhiteSpace(layer.Unit) ? "" : $" ({layer.Unit})";
            var caption = ChartAxis.Text(owner, side + unit + (activeLayer == index ? " · 当前" : ""), 11, pen.Brush);
            if (activeLayer == index) caption.SetFontWeight(FontWeights.SemiBold);
            var name = ChartAxis.Text(owner, unit.Length != 0 && layer.Label.EndsWith(unit, StringComparison.Ordinal)
                ? layer.Label[..^unit.Length] : layer.Label, 11, pen.Brush);
            caption.MaxTextWidth = Math.Max(1, size.Width * .27);
            name.MaxTextWidth = size.Width / 2 - 14;
            caption.MaxLineCount = name.MaxLineCount = 1;
            caption.Trimming = name.Trimming = TextTrimming.CharacterEllipsis;
            caption.TextAlignment = name.TextAlignment = index == 0 ? TextAlignment.Left : TextAlignment.Right;
            dc.DrawText(caption, new Point(index == 0 ? 7 : size.Width - 7 - caption.MaxTextWidth, 3));
            dc.DrawText(name, new Point(index == 0 ? 7 : size.Width - 7 - name.MaxTextWidth, 23));
        }
        var headingText = ChartAxis.Text(owner, "双 Y 轴 · 中位数对齐", 11, Midline.Brush);
        if (headingText.Width < size.Width * .42)
            dc.DrawText(headingText, new Point((size.Width - headingText.Width) / 2, 3));
    }
}
