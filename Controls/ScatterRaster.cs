using System.Buffers;
using System.Runtime.CompilerServices;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

// The point layer remains one reused Pbgra32 bitmap, with no per-point WPF visuals/geometries.
internal static class ScatterRaster
{
    // Pbgra32: RGB channels are premultiplied by alpha, rounded to the nearest byte.
    // Crosses start at 50%; same-color overlaps accumulate in the coverage buffer.
    internal sealed class PointInk(int priority, Rgb rgb)
    {
        internal readonly int Priority = priority;
        internal readonly uint[] Shades = Colors(rgb);
        internal uint Single => Shades[1];
    }

    internal sealed class Palette(ChartColors colors)
    {
        internal readonly PointInk Pass = new(16, colors.ScatterPass);
        internal readonly PointInk Fail = new(32, colors.ScatterFail);
        internal readonly PointInk Mark = new(48, colors.ScatterMark);
        internal readonly uint Connection = Premultiply(colors.ScatterLine.R, colors.ScatterLine.G, colors.ScatterLine.B, 128);
    }

    internal static readonly Palette Default = new(ChartColors.Default);

    internal static uint Premultiply(byte r, byte g, byte b, int alpha) => (uint)(alpha << 24 |
        (r * alpha + 127) / 255 << 16 | (g * alpha + 127) / 255 << 8 | (b * alpha + 127) / 255);

    private static uint[] Colors(Rgb rgb)
    {
        var colors = new uint[10];
        for (int n = 1; n < colors.Length; n++)
        {
            int alpha = (int)Math.Round(255 * (1 - Math.Pow(.5, n)), MidpointRounding.AwayFromZero);
            colors[n] = Premultiply(rgb.R, rgb.G, rgb.B, alpha);
        }
        return colors;
    }

    internal static (int X, int Y)[] CrossOffsets(double dpi, out int radius)
    {
        radius = Math.Clamp((int)Math.Ceiling(2.5 * dpi), 2, 16);
        var offsets = new (int X, int Y)[radius * 4 + 1];
        int n = 0;
        for (int d = -radius; d <= radius; d++)
        {
            offsets[n++] = (d, d);
            if (d != 0) offsets[n++] = (-d, d);
        }
        return offsets;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StampCross(uint[] pixels, int width, int height, int x, int y,
        int radius, (int X, int Y)[] offsets, PointInk ink, byte[]? coverage = null, int layers = 1, uint? layerColor = null)
    {
        uint color = layerColor ?? ink.Single;
        if (x >= radius && x < width - radius && y >= radius && y < height - radius)
        {
            int center = y * width + x;
            foreach (var offset in offsets) Pixel(pixels, coverage, center + offset.Y * width + offset.X, color, ink, layers);
        }
        else
        {
            foreach (var offset in offsets)
            {
                int px = x + offset.X, py = y + offset.Y;
                if ((uint)px < (uint)width && (uint)py < (uint)height) Pixel(pixels, coverage, py * width + px, color, ink, layers);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pixel(uint[] pixels, byte[]? coverage, int index, uint color, PointInk ink, int layers)
    {
        if (coverage == null) { pixels[index] = color; return; }
        int old = coverage[index], priority = ink.Priority;
        // Mark > fail > pass, even when two user-selected colors are identical.
        if ((old & 0xf0) > priority) return;
        int count = (old & 0xf0) == priority ? Math.Min(9, (old & 15) + layers) : layers;
        int next = priority | count;
        if (old == next) return; // Nine 50% layers already round to fully opaque.
        coverage[index] = (byte)next;
        pixels[index] = ink.Shades[count];
    }

    internal static void DrawPoints(uint[] pixels, byte[]? coverage, int width, int height, ScatterSeries series,
        double visibleMinX, double visibleMaxX, double scaleX, double biasX, double scaleY, double biasY,
        int radius, (int X, int Y)[] offsets, bool[] marked, uint? color, Palette? palette = null, double originY = 0)
    {
        palette ??= Default;
        double edge = scaleX > 0 ? (radius + 1) / scaleX : 1;
        int start = series.RasterStart(visibleMinX - edge);
        // At high density all samples still contribute. Combine identical projected centres in
        // one screen column, preserving the exact priority and opacity of overlapping crosses.
        // Waterfall strokes are order dependent, so keep their original draw order.
        int length = height + radius * 2, used = 0, column = 0;
        int[]? bins = null;
        if (coverage != null && color == null && scaleX < 1d / 64 && series.RasterCount > width * 64)
        {
            bins = ArrayPool<int>.Shared.Rent(length * 2);
            Array.Clear(bins, 0, length);
        }
        try
        {
            for (int i = start; i < series.RasterCount; i++)
            {
                var point = series.RasterPoint(i);
                if (point.Index > visibleMaxX + edge) break;
                double x = Math.FusedMultiplyAdd(point.Index, scaleX, biasX);
                double y = Math.FusedMultiplyAdd(point.Value - originY, scaleY, biasY);
                if (!double.IsFinite(x) || !double.IsFinite(y) || x < -radius - .5 || x >= width + radius + .5 ||
                    y < -radius - .5 || y >= height + radius + .5) continue;
                int px = (int)Math.Round(x), py = (int)Math.Round(y);
                bool selected = i < marked.Length && marked[i];
                var ink = selected ? palette.Mark : point.OutOfSpec ? palette.Fail : palette.Pass;
                if (bins == null)
                {
                    StampCross(pixels, width, height, px, py, radius, offsets, ink, coverage, layerColor: selected ? null : color);
                    continue;
                }
                int slot = py + radius;
                if ((uint)slot >= (uint)length) continue;
                if (px != column) { Flush(); column = px; }
                int old = bins[slot], priority = ink.Priority;
                if (old == 0) bins[length + used++] = slot;
                if (old < priority) bins[slot] = priority + 1;
                else if (old < priority + 9) bins[slot] = old + 1;
            }
            if (used != 0) Flush();
        }
        finally { if (bins != null) ArrayPool<int>.Shared.Return(bins); }

        void Flush()
        {
            for (int j = 0; j < used; j++)
            {
                int slot = bins![length + j], count = bins[slot];
                var ink = count >= palette.Mark.Priority ? palette.Mark : count >= palette.Fail.Priority ? palette.Fail : palette.Pass;
                StampCross(pixels, width, height, column, slot - radius, radius, offsets, ink, coverage, count & 15);
                bins[slot] = 0;
            }
            used = 0;
        }
    }

    internal static void DrawConnections(uint[] pixels, int width, int height, ScatterSeries series,
        double visibleMinX, double visibleMaxX, double scaleX, double biasX, double scaleY, double biasY, uint? lineColor = null,
        double originY = 0)
    {
        if (series.RasterCount < 2) return;
        uint color = lineColor ?? Default.Connection;
        // Include neighbors outside the horizontal viewport so clipped lines reach its edges.
        int start = Math.Max(0, series.RasterStart(visibleMinX) - 1);
        int end = Math.Min(series.RasterCount - 1, series.RasterStart(visibleMaxX));
        var groups = series.Groups;
        int group = groups.Length > 0 ? ScatterSeries.LowerBoundGroup(groups, series.RasterPoint(start).Index) : 0;
        int verticalX = -1, verticalMin = 0, verticalMax = 0;
        void FlushVertical()
        {
            if (verticalX < 0) return;
            for (int y = verticalMin; y <= verticalMax; y++)
                if (y % 6 < 3) pixels[y * width + verticalX] = color;
            verticalX = -1;
        }

        var previous = series.RasterPoint(start);
        for (int i = start + 1; i <= end; i++)
        {
            var a = previous; var b = series.RasterPoint(i);
            previous = b;
            bool boundary = group < groups.Length && b.Index > groups[group].EndIndex;
            if (boundary)
                while (group < groups.Length && b.Index > groups[group].EndIndex) group++;
            // Missing measurements and different Site/Wafer groups have no implied continuity.
            if (boundary || b.Index != a.Index + 1) { FlushVertical(); continue; }
            double x0 = Math.FusedMultiplyAdd(a.Index, scaleX, biasX);
            double y0 = Math.FusedMultiplyAdd(a.Value - originY, scaleY, biasY);
            double x1 = Math.FusedMultiplyAdd(b.Index, scaleX, biasX);
            double y1 = Math.FusedMultiplyAdd(b.Value - originY, scaleY, biasY);
            if (!Clip(ref x0, ref y0, ref x1, ref y1, width - 1, height - 1)) { FlushVertical(); continue; }
            int ax = (int)Math.Round(x0), ay = (int)Math.Round(y0);
            int bx = (int)Math.Round(x1), by = (int)Math.Round(y1);
            if (ax == bx)
            {
                int lo = Math.Min(ay, by), hi = Math.Max(ay, by);
                if (verticalX != ax || lo > verticalMax + 1 || hi < verticalMin - 1)
                {
                    FlushVertical(); verticalX = ax; verticalMin = lo; verticalMax = hi;
                }
                else { verticalMin = Math.Min(verticalMin, lo); verticalMax = Math.Max(verticalMax, hi); }
                continue;
            }
            FlushVertical();
            // Bresenham writes one pixel across the stroke, including at high Windows DPI.
            int dx = Math.Abs(bx - ax), dy = Math.Abs(by - ay);
            int sx = ax < bx ? 1 : -1, sy = ay < by ? 1 : -1, error = dx - dy;
            while (true)
            {
                if ((dx >= dy ? ax : ay) % 6 < 3) pixels[ay * width + ax] = color;
                if (ax == bx && ay == by) break;
                int twice = error * 2;
                if (twice > -dy) { error -= dy; ax += sx; }
                if (twice < dx) { error += dx; ay += sy; }
            }
        }
        FlushVertical();
    }

    // Clip before integer conversion/stepping: distant offscreen samples never create huge loops.
    private static bool Clip(ref double x0, ref double y0, ref double x1, ref double y1, int maxX, int maxY)
    {
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1)) return false;
        if (Math.Max(x0, x1) < 0 || Math.Min(x0, x1) > maxX ||
            Math.Max(y0, y1) < 0 || Math.Min(y0, y1) > maxY) return false;
        if (x0 >= 0 && x0 <= maxX && x1 >= 0 && x1 <= maxX &&
            y0 >= 0 && y0 <= maxY && y1 >= 0 && y1 <= maxY) return true;
        double dx = x1 - x0, dy = y1 - y0, first = 0, last = 1;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return false;
        static bool Edge(double p, double q, ref double first, ref double last)
        {
            if (p == 0) return q >= 0;
            double t = q / p;
            if (p < 0) { if (t > last) return false; first = Math.Max(first, t); }
            else { if (t < first) return false; last = Math.Min(last, t); }
            return true;
        }
        if (!Edge(-dx, x0, ref first, ref last) || !Edge(dx, maxX - x0, ref first, ref last) ||
            !Edge(-dy, y0, ref first, ref last) || !Edge(dy, maxY - y0, ref first, ref last)) return false;
        x1 = Math.Clamp(Math.FusedMultiplyAdd(last, dx, x0), 0, maxX);
        y1 = Math.Clamp(Math.FusedMultiplyAdd(last, dy, y0), 0, maxY);
        x0 = Math.Clamp(Math.FusedMultiplyAdd(first, dx, x0), 0, maxX);
        y0 = Math.Clamp(Math.FusedMultiplyAdd(first, dy, y0), 0, maxY);
        return true;
    }
}
