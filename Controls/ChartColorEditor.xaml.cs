using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class ChartColorEditor : UserControl
{
    private RadioButton _target;
    private bool _updating;
    private readonly Dictionary<Rgb, ListBoxItem> _cells = new();

    public ChartColorEditor()
    {
        InitializeComponent();
        _target = HistogramPass;
        Colors = ChartColors.Default;
        HistogramPass.IsChecked = true;
    }

    internal bool HasInputError => InputError.Text.Length != 0;

    public ChartColors Colors
    {
        get => new()
        {
            HistogramPass = (Rgb)HistogramPass.Tag, HistogramFail = (Rgb)HistogramFail.Tag,
            ScatterPass = (Rgb)ScatterPass.Tag, ScatterFail = (Rgb)ScatterFail.Tag,
            ScatterMark = (Rgb)ScatterMark.Tag, ScatterLine = (Rgb)ScatterLine.Tag
        };
        set
        {
            SetSwatch(HistogramPass, value.HistogramPass);
            SetSwatch(HistogramFail, value.HistogramFail);
            SetSwatch(ScatterPass, value.ScatterPass);
            SetSwatch(ScatterFail, value.ScatterFail);
            SetSwatch(ScatterMark, value.ScatterMark);
            SetSwatch(ScatterLine, value.ScatterLine);
            ShowColor((Rgb)_target.Tag);
        }
    }

    private static void SetSwatch(RadioButton button, Rgb color)
    {
        button.Tag = color;
        button.Background = color.ToBrush();
    }

    private void LoadMatrix(object sender, RoutedEventArgs e)
    {
        if (_cells.Count > 0) return;
        // One grayscale row, then 15 hues at 14 lightness levels (HSL).
        for (int row = 0; row < 15; row++)
        for (int column = 0; column < 15; column++)
        {
            double lightness = row == 0 ? 1 - column / 14d : 1 - row / 15d;
            double amplitude = row == 0 ? 0 : .82 * Math.Min(lightness, 1 - lightness);
            byte Channel(int phase)
            {
                double k = (phase + column * 12d / 15) % 12;
                double c = lightness - amplitude * Math.Clamp(Math.Min(k - 3, 9 - k), -1, 1);
                return (byte)Math.Round(255 * c);
            }
            var rgb = new Rgb(Channel(0), Channel(8), Channel(4));
            var label = $"{rgb}   RGB ({rgb.R}, {rgb.G}, {rgb.B})";
            var cell = new ListBoxItem
            {
                Tag = rgb, ToolTip = label, Background = rgb.ToBrush(),
                Foreground = rgb.R * 299 + rgb.G * 587 + rgb.B * 114 >= 145000 ? Brushes.Black : Brushes.White
            };
            AutomationProperties.SetName(cell, label);
            _cells.Add(rgb, cell);
            Matrix.Items.Add(cell);
        }
        ShowColor((Rgb)_target.Tag);
    }

    private void ShowColor(Rgb color, TextBox? editing = null)
    {
        _updating = true;
        InputError.Text = "";
        if (editing != Red) Red.Text = color.R.ToString();
        if (editing != Green) Green.Text = color.G.ToString();
        if (editing != Blue) Blue.Text = color.B.ToString();
        if (editing != Hex) Hex.Text = color.ToString();
        Matrix.SelectedItem = _cells.GetValueOrDefault(color);
        _updating = false;
    }

    private void TargetChanged(object sender, RoutedEventArgs e)
    {
        _target = (RadioButton)sender;
        ShowColor((Rgb)_target.Tag);
    }

    private void SwatchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || Matrix.SelectedItem is not ListBoxItem { Tag: Rgb color }) return;
        SetSwatch(_target, color);
        ShowColor(color);
    }

    private void ChannelChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        Rgb color;
        if (sender == Hex)
        {
            var text = Hex.Text.AsSpan();
            if (text.StartsWith("#")) text = text[1..];
            if (text.Length != 6 || !uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hex))
            {
                InputError.Text = "请输入六位十六进制色值，如 #4682B4。";
                Matrix.SelectedItem = null;
                return;
            }
            color = new((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
        }
        else
        {
            if (!byte.TryParse(Red.Text, out byte r) || !byte.TryParse(Green.Text, out byte g) || !byte.TryParse(Blue.Text, out byte b))
            {
                InputError.Text = "R、G、B 各填 0 到 255 的整数。";
                Matrix.SelectedItem = null;
                return;
            }
            color = new(r, g, b);
        }
        SetSwatch(_target, color);
        ShowColor(color, (TextBox)sender);
    }

    private void ResetSelected(object sender, RoutedEventArgs e)
    {
        var defaults = ChartColors.Default;
        var color = _target.Name switch
        {
            nameof(HistogramPass) => defaults.HistogramPass,
            nameof(HistogramFail) => defaults.HistogramFail,
            nameof(ScatterPass) => defaults.ScatterPass,
            nameof(ScatterFail) => defaults.ScatterFail,
            nameof(ScatterMark) => defaults.ScatterMark,
            _ => defaults.ScatterLine
        };
        SetSwatch(_target, color);
        ShowColor(color);
    }

    private void ResetAll(object sender, RoutedEventArgs e) => Colors = ChartColors.Default;
}
