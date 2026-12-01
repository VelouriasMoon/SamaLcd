using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SamaLcd.Themes;
using SkiaSharp;
using WinForms = System.Windows.Forms;

namespace SamaLcd.App.Editor;

/// <summary>Reflection-based property editor for theme elements and theme settings.</summary>
public sealed class PropertyPanel : ScrollViewer
{
    private readonly StackPanel _stack = new() { Margin = new Thickness(8) };
    private ThemeDocument? _doc;
    private object? _target;
    private static string[]? s_fonts;

    /// <summary>Raised after a property was changed.</summary>
    public event Action? Edited;

    /// <summary>Show and type font sizes in points (pt = px * 0.75) instead of pixels.</summary>
    public static bool FontPoints { get; set; }

    /// <summary>Natural pixel size of an element's image (set by the editor).</summary>
    public Func<Element, (float W, float H)?>? NaturalSize { get; set; }
    /// <summary>Whether typing a width/height for images keeps the aspect ratio.</summary>
    public Func<bool>? KeepAspect { get; set; }
    /// <summary>Fit / Fill / Stretch / Original / Center buttons for images (handled by the editor).</summary>
    public event Action<Element, string>? ImageAction;

    public PropertyPanel()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Content = _stack;
    }

    public void Show(ThemeDocument doc, object? target)
    {
        _doc = doc;
        _target = target;
        Rebuild();
    }

    public void Rebuild()
    {
        _stack.Children.Clear();
        if (_doc == null) return;
        var target = _target ?? _doc.Theme;
        Header(target is Element e ? $"{TypeLabel(e)}" : "Theme");
        if (target is ImageElement or AnimationElement)
        {
            var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 6) };
            foreach (var (label, action, tip) in new[]
            {
                ("Fit", "fit", "Scale to fit inside the screen, keeping the aspect ratio"),
                ("Fill", "fill", "Scale to cover the whole screen, keeping the aspect ratio (edges may be cut off)"),
                ("Stretch", "stretch", "Stretch to exactly the screen size"),
                ("1:1", "original", "Original image size"),
                ("Center", "center", "Center on the screen"),
            })
            {
                var b = new Button { Content = label, Margin = new Thickness(1), ToolTip = tip };
                b.Click += (_, _) => ImageAction?.Invoke((Element)target, action);
                row.Children.Add(b);
            }
            _stack.Children.Add(row);
        }
        AddProperties(target, target is Theme ? ThemeOrder : ElementOrder);
    }

    private static readonly string[] ElementOrder = ["Name", "Group", "Locked", "Shape", "Text", "Prefix", "Suffix", "Image", "Source", "X", "Y", "PivotX", "PivotY", "Width", "Height"];
    private static readonly string[] ThemeOrder = ["Name", "Width", "Height", "Background", "BackgroundImage", "BackgroundVideo"];

    public static string TypeLabel(Element e) => e switch
    {
        TextElement t when t.Data != null && t.Data.Source is not ("" or "StaticText") => "Value text",
        TextElement => "Text",
        ImageElement => "Image",
        BarElement => "Bar",
        ArcElement => "Arc",
        NeedleElement => "Needle",
        ChartElement => "Chart",
        AnimationElement => "Animation (GIF)",
        WeatherIconElement => "Weather icon",
        ShapeElement sh => sh.Shape.ToString(),
        GridElement => "Text grid",
        _ => e.GetType().Name,
    };

    // ------------------------------------------------------------------ building

    private void AddProperties(object target, string[] order)
    {
        var props = target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() == null && p.Name != "Version" && p.Name != "Elements")
            .OrderBy(p => Array.IndexOf(order, p.Name) is var i && i >= 0 ? i : 100)
            .ThenBy(p => p.PropertyType == typeof(FontSpec) || p.PropertyType == typeof(DataBinding) ? 1 : 0)
            .ToList();
        foreach (var p in props)
        {
            if (target is ShapeElement shp && !ShapeUses(shp.Shape, p.Name)) continue;
            if (p.PropertyType == typeof(FontSpec))
            {
                Header("Font");
                AddProperties(p.GetValue(target)!, ["Family", "Size", "Bold", "Italic", "Color", "OutlineColor", "OutlineWidth"]);
            }
            else if (p.PropertyType == typeof(DataBinding))
            {
                if (target is not (ImageElement or AnimationElement or ShapeElement or WeatherIconElement or GridElement)) AddBinding(target, p); // data does nothing for these
            }
            else
            {
                AddRow(target, p);
            }
        }
    }

    private static bool ShapeUses(ShapeKind kind, string prop) => prop switch
    {
        "CornerRadius" => kind == ShapeKind.Rectangle,
        "Sides" => kind is ShapeKind.Polygon or ShapeKind.Star,
        "Direction" => kind == ShapeKind.Line,
        "StarDepth" => kind == ShapeKind.Star,
        "FillColor" or "GradientColor" or "GradientMode" or "GradientAngle" => kind != ShapeKind.Line,
        _ => true,
    };

    private void Header(string text) =>
        _stack.Children.Add(new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 4),
            Foreground = new SolidColorBrush(Color.FromRgb(140, 190, 255)),
        });

    private void Row(string label, UIElement editor, string? tip = null)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip, Foreground = Brushes.Gainsboro };
        Grid.SetColumn(editor, 1);
        g.Children.Add(l);
        g.Children.Add(editor);
        _stack.Children.Add(g);
    }

    private static string Pretty(string name) => name switch
    {
        "BackgroundVideoPanelNative" => "Video pre-encoded",
        "BackgroundImage" => "Background image",
        "BackgroundVideo" => "Background video",
        "GradientAcross" => "Gradient across",
        _ => PrettyAuto(name),
    };

    private static string PrettyAuto(string name) =>
        string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1]) ? " " + char.ToLower(c) : c.ToString()));

    private void Set(object target, PropertyInfo p, object? value)
    {
        if (Equals(p.GetValue(target), value)) return;
        _doc!.Edit(() => p.SetValue(target, value));
        Edited?.Invoke();
    }

    private void AddRow(object target, PropertyInfo p)
    {
        var t = p.PropertyType;
        var u = Nullable.GetUnderlyingType(t) ?? t;
        object? v = p.GetValue(target);
        string label = Pretty(p.Name);

        if (u == typeof(bool))
        {
            var cb = new CheckBox { IsChecked = v as bool? ?? false, VerticalAlignment = VerticalAlignment.Center };
            cb.Click += (_, _) => Set(target, p, cb.IsChecked == true);
            Row(label, cb);
            return;
        }
        if (u.IsEnum)
        {
            var combo = new ComboBox { ItemsSource = Enum.GetNames(u), SelectedItem = v?.ToString() };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is not string sv) return;
                Set(target, p, Enum.Parse(u, sv));
                if (p.Name == "Shape") Dispatcher.BeginInvoke(Rebuild);
            };
            Row(label, combo);
            return;
        }
        if (target is FontSpec && p.Name == "Size" && FontPoints)
        {
            float px = (float)(v ?? 0f);
            var box = CommitBox((px * 0.75f).ToString("0.##", CultureInfo.InvariantCulture), s =>
            {
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) && pt > 0)
                    Set(target, p, (float)Math.Round(pt / 0.75, 2));
            });
            Row("Size (pt)", box, "Points, like Word or SAMA (1 pt = 1.333 px). Switch units in the toolbar.");
            return;
        }
        if (u == typeof(float) || u == typeof(int) || u == typeof(double))
        {
            bool nullable = t != u;
            string shown = v switch
            {
                float f => f.ToString("0.##", CultureInfo.InvariantCulture),
                double d => d.ToString("0.##", CultureInfo.InvariantCulture),
                _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
            };
            var tb = CommitBox(shown, s =>
            {
                if (string.IsNullOrWhiteSpace(s) && nullable) { Set(target, p, null); return; }
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return;
                object boxed = u == typeof(int) ? (int)Math.Round(d)
                             : u == typeof(float) ? (object)(float)d
                             : d;
                if (p.Name is "Width" or "Height" && target is ImageElement or AnimationElement && KeepAspect?.Invoke() == true)
                {
                    SetSizeKeepingAspect((Element)target, p.Name == "Width", (float)d);
                    return;
                }
                Set(target, p, boxed);
            });
            tb.ToolTip = nullable ? "Leave empty for automatic" : null;
            Row(target is FontSpec && p.Name == "Size" ? "Size (px)" : label, tb, nullable ? "Leave empty for automatic" : null);
            return;
        }
        if (u == typeof(string))
        {
            string name = p.Name;
            if (name.Contains("Color") || name == "Background")
                Row(label, ColorEditor(target, p, v as string));
            else if (name is "Image" or "BackgroundImage")
                Row(label, FileEditor(target, p, v as string, "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*", "images"));
            else if (name == "BackgroundVideo")
                Row(label, FileEditor(target, p, v as string, "Videos|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.gif|All files|*.*", ""));
            else if (name == "Source" && target is AnimationElement)
                Row(label, FileEditor(target, p, v as string, "Animations|*.gif;*.webp|All files|*.*", "images"));
            else if (name == "Text" && target is GridElement)
                Row(label, MultiLineBox(v as string ?? "", s => Set(target, p, s)),
                    "One line per row, cells separated by spaces. Live values: {CPULOAD}, {GPUTEMP}, {TIME:HH:mm} ...");
            else if (name == "Group" && target is Element)
                Row(label, CommitBox(v as string ?? "", s => Set(target, p, string.IsNullOrWhiteSpace(s) ? null : s.Trim())),
                    "Folder in the layer list. Type an existing group's name to move this element into it; clear to ungroup.");
            else if (name == "Family")
                Row(label, FontEditor(target, p, v as string));
            else
                Row(label, CommitBox(v as string ?? "", s => Set(target, p, s.Length == 0 && t != typeof(string) ? null : s)));
            return;
        }
    }

    /// <summary>Set width or height of an image/GIF and adjust the other side to keep its proportions.</summary>
    private void SetSizeKeepingAspect(Element e, bool width, float value)
    {
        var nat = NaturalSize?.Invoke(e);
        float? cw = e is ImageElement i ? i.Width : ((AnimationElement)e).Width;
        float? ch = e is ImageElement i2 ? i2.Height : ((AnimationElement)e).Height;
        float rw = cw ?? nat?.W ?? 1, rh = ch ?? nat?.H ?? 1;
        float ratio = rh > 0 ? rw / rh : 1;
        float w = width ? value : value * ratio;
        float h = width ? (ratio > 0 ? value / ratio : value) : value;
        _doc!.Edit(() =>
        {
            if (e is ImageElement ie) { ie.Width = MathF.Round(w, 1); ie.Height = MathF.Round(h, 1); }
            else if (e is AnimationElement ae) { ae.Width = MathF.Round(w, 1); ae.Height = MathF.Round(h, 1); }
        });
        Edited?.Invoke();
        Rebuild();
    }

    private static TextBox MultiLineBox(string text, Action<string> commit)
    {
        var tb = new TextBox
        {
            Text = text.Replace("\n", "\r\n"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
        };
        tb.LostKeyboardFocus += (_, _) => commit(tb.Text.Replace("\r\n", "\n"));
        return tb;
    }

    private static TextBox CommitBox(string text, Action<string> commit)
    {
        var tb = new TextBox { Text = text };
        void Do() => commit(tb.Text);
        tb.LostKeyboardFocus += (_, _) => Do();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Do(); e.Handled = true; } };
        return tb;
    }

    private UIElement ColorEditor(object target, PropertyInfo p, string? value)
    {
        var panel = new DockPanel();
        var swatch = new Border
        {
            Width = 26,
            Margin = new Thickness(0, 0, 4, 0),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            Background = Brush(value),
            Cursor = Cursors.Hand,
            ToolTip = "Pick a color",
        };
        var tb = CommitBox(value ?? "", s => Set(target, p, string.IsNullOrWhiteSpace(s) ? null : s.Trim()));
        swatch.MouseLeftButtonUp += (_, _) =>
        {
            if (ColorPicker.Pick(Window.GetWindow(this), value) is not string picked) return;
            Set(target, p, picked);
            Rebuild();
        };
        DockPanel.SetDock(swatch, Dock.Left);
        panel.Children.Add(swatch);
        panel.Children.Add(tb);
        tb.ToolTip = "#RRGGBB or #AARRGGBB (empty = none)";
        return panel;
    }

    private static Brush Brush(string? s)
    {
        if (string.IsNullOrEmpty(s)) return Brushes.Transparent;
        var c = ThemeRenderer.Color(s);
        return new SolidColorBrush(Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
    }

    private UIElement FileEditor(object target, PropertyInfo p, string? value, string filter, string subfolder)
    {
        var panel = new DockPanel();
        var browse = new Button { Content = "…", Width = 26, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Choose a file" };
        var clear = new Button { Content = "✕", Width = 22, Margin = new Thickness(2, 0, 0, 0), ToolTip = "Remove" };
        var tb = new TextBox { Text = value ?? "", IsReadOnly = true };
        browse.Click += (_, _) =>
        {
            using var dlg = new WinForms.OpenFileDialog { Filter = filter };
            if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;
            Set(target, p, _doc!.ImportAsset(dlg.FileName, subfolder));
            Rebuild();
        };
        clear.Click += (_, _) => { Set(target, p, p.PropertyType == typeof(string) && Nullable.GetUnderlyingType(p.PropertyType) == null && target is not Theme ? "" : null); Rebuild(); };
        DockPanel.SetDock(clear, Dock.Right);
        DockPanel.SetDock(browse, Dock.Right);
        panel.Children.Add(clear);
        panel.Children.Add(browse);
        panel.Children.Add(tb);
        return panel;
    }

    private UIElement FontEditor(object target, PropertyInfo p, string? value)
    {
        s_fonts ??= SKFontManager.Default.FontFamilies.Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var combo = new ComboBox { IsEditable = true, ItemsSource = s_fonts, Text = value ?? "" };
        combo.LostKeyboardFocus += (_, _) => Set(target, p, combo.Text);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is string s) Set(target, p, s); };
        var panel = new DockPanel();
        var file = new Button { Content = "…", Width = 26, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Use a font file (.ttf/.otf) shipped with the theme" };
        file.Click += (_, _) =>
        {
            using var dlg = new WinForms.OpenFileDialog { Filter = "Fonts|*.ttf;*.otf" };
            if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;
            Set(target, p, _doc!.ImportAsset(dlg.FileName, "fonts"));
            Rebuild();
        };
        DockPanel.SetDock(file, Dock.Right);
        panel.Children.Add(file);
        panel.Children.Add(combo);
        return panel;
    }

    private void AddBinding(object target, PropertyInfo p)
    {
        Header("Data");
        var b = p.GetValue(target) as DataBinding;
        bool isText = target is TextElement;
        var on = new CheckBox { IsChecked = b != null, Content = isText ? "Show live data" : "Driven by data" };
        on.Click += (_, _) =>
        {
            Set(target, p, on.IsChecked == true ? new DataBinding { Source = "CPULOAD" } : null);
            Rebuild();
        };
        _stack.Children.Add(on);
        if (b == null) return;

        var items = DataSources.All.Select(s => new ComboBoxItem { Content = $"{s.Group}: {s.Label}", Tag = s.Key }).ToList();
        if (!DataSources.All.Any(s => s.Key == b.Source))
            items.Insert(0, new ComboBoxItem { Content = b.Source, Tag = b.Source });
        var src = new ComboBox { ItemsSource = items, SelectedItem = items.FirstOrDefault(i => (string)i.Tag == b.Source) };
        src.SelectionChanged += (_, _) =>
        {
            if (src.SelectedItem is not ComboBoxItem it) return;
            string key = (string)it.Tag;
            _doc!.Edit(() =>
            {
                b.Source = key;
                b.Sub = DataSources.Find(key)?.Subs?.FirstOrDefault();
            });
            Edited?.Invoke();
            Rebuild();
        };
        Row("Source", src);

        var subs = DataSources.Find(b.Source)?.Subs;
        if (subs != null)
        {
            var sub = new ComboBox { IsEditable = true, ItemsSource = subs, Text = b.Sub ?? "" };
            sub.SelectionChanged += (_, _) => { if (sub.SelectedItem is string s) { _doc!.Edit(() => b.Sub = s); Edited?.Invoke(); } };
            sub.LostKeyboardFocus += (_, _) => { if (sub.Text != b.Sub) { _doc!.Edit(() => b.Sub = sub.Text); Edited?.Invoke(); } };
            Row(b.Source is "TIME" or "DATE" or "DAY" ? "Format" : "Which", sub);
        }
        foreach (var name in new[] { "ShowUnit", "Fahrenheit", "Min", "Max" })
        {
            if (!isText && name is "ShowUnit" or "Fahrenheit") continue; // only text shows units
            AddRow(b, typeof(DataBinding).GetProperty(name)!);
        }
    }
}
