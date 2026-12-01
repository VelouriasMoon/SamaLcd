using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace SamaLcd.App.Editor;

/// <summary>
/// Color picker with opacity: saturation/value square, hue slider, alpha slider, hex box,
/// old/new preview and recently used colors. Returns "#RRGGBB" or "#AARRGGBB".
/// </summary>
public sealed class ColorPicker : Window
{
    private static readonly List<Color> Recent = [];

    private double _h, _s, _v;   // 0..360, 0..1, 0..1
    private byte _a = 255;
    private bool _updating;

    private readonly Image _svImage = new() { Width = 300, Height = 300, Stretch = Stretch.Fill, Cursor = Cursors.Cross };
    private readonly Canvas _svCanvas = new() { Width = 300, Height = 300, ClipToBounds = true };
    private readonly Ellipse _svMark = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Slider _hue = new() { Minimum = 0, Maximum = 360, Width = 300, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Slider _alpha = new() { Minimum = 0, Maximum = 255, Width = 198 };
    private readonly TextBlock _alphaText = new() { Width = 46, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _hex = new() { Width = 110 };
    private readonly Border _old = new() { Width = 60, Height = 36 };
    private readonly Border _new = new() { Width = 60, Height = 36 };
    private readonly WrapPanel _recent = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };

    public string? Result { get; private set; }

    /// <summary>Development aid: render the picker to a PNG.</summary>
    public static void Snapshot(string current, string file)
    {
        var w = new ColorPicker(current, true) { Left = -20000, ShowInTaskbar = false };
        w.Show();
        w.UpdateLayout();
        var rtb = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render((Visual)w.Content);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = System.IO.File.Create(file)) enc.Save(fs);
        w.Close();
    }

    public static string? Pick(Window? owner, string? current, bool allowAlpha = true)
    {
        var w = new ColorPicker(current, allowAlpha) { Owner = owner };
        if (owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w.ShowDialog() == true ? w.Result : null;
    }

    private ColorPicker(string? current, bool allowAlpha)
    {
        Title = "Pick a color";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(36, 38, 44));
        Foreground = Brushes.Gainsboro;

        var c = Parse(current) ?? Colors.White;
        _a = allowAlpha ? c.A : (byte)255;
        (_h, _s, _v) = ToHsv(c);
        _old.Background = Checker(new SolidColorBrush(c));

        // --- layout
        _svCanvas.Children.Add(_svImage);
        _svCanvas.Children.Add(_svMark);
        _svCanvas.MouseLeftButtonDown += (_, e) => { _svCanvas.CaptureMouse(); PickSv(e.GetPosition(_svCanvas)); };
        _svCanvas.MouseMove += (_, e) => { if (_svCanvas.IsMouseCaptured) PickSv(e.GetPosition(_svCanvas)); };
        _svCanvas.MouseLeftButtonUp += (_, _) => _svCanvas.ReleaseMouseCapture();

        _hue.Background = HueBrush();
        _hue.ValueChanged += (_, _) => { if (_updating) return; _h = _hue.Value; Sync(rebuildSquare: true); };
        _alpha.ValueChanged += (_, _) => { if (_updating) return; _a = (byte)_alpha.Value; Sync(); };
        _hex.LostKeyboardFocus += (_, _) => FromHex();
        _hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) { FromHex(); e.Handled = true; } };

        var left = new StackPanel();
        left.Children.Add(new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Child = _svCanvas, HorizontalAlignment = HorizontalAlignment.Left });
        left.Children.Add(_hue);
        if (allowAlpha)
        {
            var arow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            arow.Children.Add(new TextBlock { Text = "Opacity", Width = 56, VerticalAlignment = VerticalAlignment.Center });
            arow.Children.Add(_alpha);
            arow.Children.Add(_alphaText);
            left.Children.Add(arow);
        }
        left.Children.Add(new TextBlock { Text = "Recent", Margin = new Thickness(0, 10, 0, 0), Foreground = Brushes.Silver });
        left.Children.Add(_recent);

        var right = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        var previews = new StackPanel { Orientation = Orientation.Horizontal };
        var oldCol = new StackPanel(); oldCol.Children.Add(new TextBlock { Text = "Old", FontSize = 11 }); oldCol.Children.Add(_old);
        var newCol = new StackPanel { Margin = new Thickness(6, 0, 0, 0) }; newCol.Children.Add(new TextBlock { Text = "New", FontSize = 11 }); newCol.Children.Add(_new);
        previews.Children.Add(oldCol);
        previews.Children.Add(newCol);
        right.Children.Add(previews);
        right.Children.Add(new TextBlock { Text = "Hex", Margin = new Thickness(0, 12, 0, 2) });
        right.Children.Add(_hex);
        right.Children.Add(new TextBlock
        {
            Text = allowAlpha ? "#RRGGBB or\n#AARRGGBB" : "#RRGGBB",
            FontSize = 11,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 2, 0, 0),
        });
        var ok = new Button { Content = "OK", IsDefault = true, Margin = new Thickness(0, 30, 0, 4), Padding = new Thickness(0, 4, 0, 4) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(0, 4, 0, 4) };
        ok.Click += (_, _) =>
        {
            FromHex();
            var col = Current();
            Recent.Remove(col);
            Recent.Insert(0, col);
            if (Recent.Count > 16) Recent.RemoveAt(Recent.Count - 1);
            Result = ToHex(col);
            DialogResult = true;
        };
        right.Children.Add(ok);
        right.Children.Add(cancel);

        var root = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14) };
        root.Children.Add(left);
        root.Children.Add(right);
        Content = root;

        foreach (var r in Recent)
        {
            var sw = new Border { Width = 26, Height = 20, Margin = new Thickness(0, 0, 4, 4), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Background = Checker(new SolidColorBrush(r)), Cursor = Cursors.Hand, ToolTip = ToHex(r) };
            var col = r;
            sw.MouseLeftButtonUp += (_, _) => { _a = allowAlpha ? col.A : (byte)255; (_h, _s, _v) = ToHsv(col); Sync(rebuildSquare: true); };
            _recent.Children.Add(sw);
        }
        Sync(rebuildSquare: true);
    }

    private void PickSv(Point p)
    {
        _s = Math.Clamp(p.X / _svCanvas.Width, 0, 1);
        _v = 1 - Math.Clamp(p.Y / _svCanvas.Height, 0, 1);
        Sync();
    }

    private Color Current()
    {
        var c = FromHsv(_h, _s, _v);
        return Color.FromArgb(_a, c.R, c.G, c.B);
    }

    private void Sync(bool rebuildSquare = false)
    {
        _updating = true;
        if (rebuildSquare) _svImage.Source = SquareBitmap(_h);
        _hue.Value = _h;
        _alpha.Value = _a;
        _alphaText.Text = $"{Math.Round(_a / 2.55)}%";
        Canvas.SetLeft(_svMark, _s * _svCanvas.Width - 6);
        Canvas.SetTop(_svMark, (1 - _v) * _svCanvas.Height - 6);
        _svMark.Stroke = _v > 0.5 && _s < 0.4 ? Brushes.Black : Brushes.White;
        var c = Current();
        _new.Background = Checker(new SolidColorBrush(c));
        if (!_hex.IsKeyboardFocused) _hex.Text = ToHex(c);
        _updating = false;
    }

    private void FromHex()
    {
        if (Parse(_hex.Text) is not Color c) return;
        if (_alpha.Parent == null) c.A = 255;
        _a = c.A;
        (_h, _s, _v) = ToHsv(c);
        Sync(rebuildSquare: true);
    }

    // ---------------------------------------------------------------- helpers

    private static BitmapSource SquareBitmap(double hue)
    {
        const int n = 128;
        var px = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                var c = FromHsv(hue, x / (double)(n - 1), 1 - y / (double)(n - 1));
                int o = (y * n + x) * 4;
                px[o] = c.B; px[o + 1] = c.G; px[o + 2] = c.R; px[o + 3] = 255;
            }
        return BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, px, n * 4);
    }

    private static Brush HueBrush()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++) b.GradientStops.Add(new GradientStop(FromHsv(i * 60, 1, 1), i / 6.0));
        return b;
    }

    /// <summary>Show transparency over a checkerboard.</summary>
    private static Brush Checker(Brush top)
    {
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        dg.Children.Add(new GeometryDrawing(Brushes.LightGray, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        dg.Children.Add(new GeometryDrawing(Brushes.LightGray, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        var checker = new DrawingBrush(dg) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        var all = new DrawingGroup();
        all.Children.Add(new GeometryDrawing(checker, null, new RectangleGeometry(new Rect(0, 0, 60, 36))));
        all.Children.Add(new GeometryDrawing(top, null, new RectangleGeometry(new Rect(0, 0, 60, 36))));
        return new DrawingBrush(all);
    }

    public static Color? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().TrimStart('#');
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return null;
        return s.Length switch
        {
            6 => Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v),
            8 => Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v),
            _ => null,
        };
    }

    public static string ToHex(Color c) => c.A == 255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
        return (h, max == 0 ? 0 : d / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = (h % 360) switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}
