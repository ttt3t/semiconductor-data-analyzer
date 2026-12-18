using System.Windows;
using System.Windows.Media;

namespace SemiconductorCsvAnalyzer.Controls;

internal sealed record PlotOverlay<T>(string Label, string Unit, Color Color, T Data)
{
    internal double? Median { get; init; }
    internal (double Min, double Max)? Limits { get; init; }
}

internal static class PlotOverlay
{
    private static readonly Color[] Colors =
    [
        Color.FromRgb(36, 107, 206), Color.FromRgb(213, 77, 43), Color.FromRgb(16, 135, 98),
        Color.FromRgb(132, 72, 186), Color.FromRgb(182, 119, 15), Color.FromRgb(14, 139, 155),
        Color.FromRgb(199, 58, 122), Color.FromRgb(101, 118, 43)
    ];

    internal static Color ColorAt(int index)
    {
        if (index < Colors.Length) return Colors[index];
        double angle = index * 2.399963229728653; // Golden angle separates successive hues.
        byte Channel(double phase) => (byte)Math.Round(122 + 82 * Math.Cos(angle + phase));
        return Color.FromRgb(Channel(0), Channel(2 * Math.PI / 3), Channel(4 * Math.PI / 3));
    }

    internal static string ValueTitle<T>(IReadOnlyList<PlotOverlay<T>> layers)
        => layers.All(layer => layer.Unit == layers[0].Unit) ? ChartAxis.ValueTitle(layers[0].Unit) : "测量值（单位见图例）";

    internal static void DrawLegend<T>(DrawingContext dc, Visual owner, IReadOnlyList<PlotOverlay<T>> layers,
        double left, double right, double y)
    {
        double available = right - left;
        if (available < 40) return;
        int shown = Math.Min(layers.Count, Math.Max(1, (int)(available / 90)));
        var remaining = shown < layers.Count ? ChartAxis.Text(owner, $"+{layers.Count - shown}", 10, Brushes.DimGray) : null;
        double width = (available - (remaining?.Width ?? 0) - (remaining == null ? 0 : 6)) / shown;
        for (int i = 0; i < shown; i++)
        {
            var layer = layers[i];
            var text = ChartAxis.Text(owner, layer.Label, 10);
            text.MaxTextWidth = Math.Max(1, width - 18);
            text.MaxLineCount = 1;
            text.Trimming = TextTrimming.CharacterEllipsis;
            var brush = new SolidColorBrush(layer.Color);
            brush.Freeze();
            dc.DrawRectangle(brush, null, new Rect(left, y + 3, 9, 9));
            dc.DrawText(text, new Point(left + 13, y));
            left += width;
        }
        if (remaining != null) dc.DrawText(remaining, new Point(left + 2, y));
    }
}
