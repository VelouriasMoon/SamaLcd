using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SamaLcd.Core;
using SamaLcd.Themes;
using SkiaSharp;
using WinForms = System.Windows.Forms;

namespace SamaLcd.App.Editor;

/// <summary>
/// Visual theme editor: live canvas with multi-select, drag/resize with snapping and guides,
/// alignment tools, layer list, property panel and background controls.
/// </summary>
public sealed class EditorWindow : Window
{
    private readonly Func<IReadOnlyList<DeviceWorker>> _workers;
    private readonly Action<DeviceWorker, string> _assignTheme;

    private ThemeDocument? _doc;
    private ThemeRenderer? _renderer;
    private readonly List<Element> _sel = [];
    private Element? Primary => _sel.Count > 0 ? _sel[^1] : null;

    // UI
    private readonly ComboBox _themeCombo = new() { Width = 260, Margin = new Thickness(4, 0, 4, 0) };
    private readonly ComboBox _screenCombo = new() { Width = 90, Margin = new Thickness(4, 0, 4, 0) };
    private readonly ListBox _layers = new() { Margin = new Thickness(0, 4, 0, 4), SelectionMode = SelectionMode.Extended };
    private readonly PropertyPanel _props = new();
    private readonly Image _preview = new() { Stretch = Stretch.Fill };
    private readonly Canvas _overlay = new() { Background = Brushes.Transparent, ClipToBounds = false };
    private readonly Grid _surface = new();
    private readonly Viewbox _viewbox = new() { Stretch = Stretch.Uniform, Margin = new Thickness(16) };
    private readonly List<Rectangle> _selRects = [];
    private readonly List<Line> _guides = [];
    private readonly Rectangle[] _handles = new Rectangle[4];
    private readonly Ellipse _roundGuide = new() { Stroke = new SolidColorBrush(Color.FromArgb(120, 255, 80, 80)), IsHitTestVisible = false, StrokeDashArray = [6, 4] };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 2, 8, 2), Foreground = Brushes.Silver };
    private readonly CheckBox _guide = new() { Content = "Round guide", IsChecked = true, Foreground = Brushes.Gainsboro, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _snap = new() { Content = "Snap", IsChecked = true, Foreground = Brushes.Gainsboro, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Snap to the screen and other elements (hold Alt to drag freely)" };
    private readonly CheckBox _runScript = new() { Content = "Run script", IsChecked = true, Foreground = Brushes.Gainsboro, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0), ToolTip = "Run the theme's script.js on the canvas (untick to edit the plain layout)" };
    // script preview runs on a copy of the theme so it never changes what you edit
    private Theme? _scriptTheme;
    private ThemeRenderer? _scriptRenderer;
    private ScriptHost? _scriptHost;
    private DateTime _scriptStamp;
    private long _scriptCheckTick;
    private bool _scriptDirty = true;
    private readonly CheckBox _playVideo = new() { Content = "Play video", IsChecked = true, Foreground = Brushes.Gainsboro, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0), ToolTip = "Play the background video on the canvas (as it will appear on the screen)" };
    private VideoPreview? _video;
    private string? _videoKey;
    private int _videoVersion = -1;
    private SKImage? _videoFrame;
    private readonly ComboBox _fontUnits = new() { Width = 56, Margin = new Thickness(2, 0, 2, 0), ItemsSource = new[] { "px", "pt" }, ToolTip = "Font size units in the properties panel (files always store pixels)" };
    private readonly CheckBox _keepAspect = new() { Content = "Keep aspect", IsChecked = true, Foreground = Brushes.Gainsboro, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Images and GIFs keep their proportions when resized (hold Shift to do the opposite)" };
    private readonly ComboBox _bgFit = new() { Width = 80, Margin = new Thickness(2, 0, 2, 0), ItemsSource = Enum.GetNames<ImageFit>(), ToolTip = "How the background image is scaled: Stretch = exact screen size, Fill = cover (crops), Fit = whole image visible" };
    private readonly Border _bgSwatch = new() { Width = 26, Height = 20, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = "Background color", Margin = new Thickness(4, 0, 4, 0) };
    private readonly TextBlock _bgInfo = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Silver, Margin = new Thickness(6, 0, 6, 0) };
    private WriteableBitmap? _bitmap;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _syncingLayers;

    // drag state
    private enum Drag { None, Move, Resize }
    private Drag _drag;
    private int _handle;
    private Point _dragStart;
    private SKRect _startBounds;
    private Dictionary<Element, string> _startJson = [];
    private bool _dragChanged;
    private readonly List<(bool Vertical, float Pos)> _activeGuides = [];

    /// <summary>Raised when the px/pt choice changes (the app persists it).</summary>
    public event Action<bool>? FontUnitsChanged;

    private readonly Action<DeviceWorker> _showClock;

    public EditorWindow(Func<IReadOnlyList<DeviceWorker>> workers, Action<DeviceWorker, string> assignTheme, Action<DeviceWorker> showClock)
    {
        _workers = workers;
        _assignTheme = assignTheme;
        _showClock = showClock;
        Title = "SamaLcd Theme Editor";
        Width = 1450;
        Height = 900;
        Background = new SolidColorBrush(Color.FromRgb(30, 32, 38));
        Foreground = Brushes.Gainsboro;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = BuildUi();
        Loaded += (_, _) => { RefreshThemeList(); if (_themeCombo.Items.Count > 0) _themeCombo.SelectedIndex = 0; };
        Closing += OnClosing;
        _timer.Tick += (_, _) =>
        {
            Render();
            // follow animations frame by frame, otherwise refresh twice a second for live values
            var now = DateTime.Now;
            var r = _scriptRenderer ?? _renderer;
            double ms = r != null ? (r.NextChange(now) - now).TotalMilliseconds : 500;
            if (_video != null) ms = Math.Min(ms, 40);
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(ms, 33, 500));
        };
        _timer.Start();
        PreviewKeyDown += OnKey;
    }

    // ================================================================== layout

    private UIElement BuildUi()
    {
        var root = new DockPanel { Background = new SolidColorBrush(Color.FromRgb(30, 32, 38)) };

        // ---- toolbar row 1: documents
        var bar = new WrapPanel { Margin = new Thickness(6, 6, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(Label("Theme"));
        _themeCombo.SelectionChanged += (_, _) => { if (_themeCombo.SelectedItem is string n) OpenTheme(n); };
        bar.Children.Add(_themeCombo);
        bar.Children.Add(Btn("New for AIO", () => NewTheme(480, 480)));
        bar.Children.Add(Btn("New for Case", () => NewTheme(1280, 800)));
        bar.Children.Add(Btn("Save", Save, "Ctrl+S"));
        bar.Children.Add(Btn("Save as…", SaveAs));
        bar.Children.Add(Btn("Delete…", DeleteTheme, "Delete this theme and its files"));
        bar.Children.Add(Sep());
        bar.Children.Add(Btn("Edit script", EditScript, "Open this theme's script.js (animations: blinking, moving, changing text...). Created from a commented starter if missing."));
        _runScript.Click += (_, _) => { _scriptDirty = true; Render(); };
        bar.Children.Add(_runScript);
        bar.Children.Add(Sep());
        bar.Children.Add(Btn("Undo", () => _doc?.Undo(), "Ctrl+Z"));
        bar.Children.Add(Btn("Redo", () => _doc?.Redo(), "Ctrl+Y"));
        bar.Children.Add(Sep());
        bar.Children.Add(Label("Show on"));
        foreach (var w in _workers()) _screenCombo.Items.Add(new ComboBoxItem { Content = ShortName(w.Profile), Tag = w });
        if (_screenCombo.Items.Count > 0) _screenCombo.SelectedIndex = 0;
        bar.Children.Add(_screenCombo);
        bar.Children.Add(Btn("Apply to screen", ApplyToScreen, "Saves and shows this theme on the selected screen"));
        _guide.Click += (_, _) => UpdateOverlay();
        bar.Children.Add(_guide);
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        // ---- toolbar row 2: background + alignment
        var bar2 = new WrapPanel { Margin = new Thickness(6, 2, 6, 4), VerticalAlignment = VerticalAlignment.Center };
        bar2.Children.Add(Label("Background"));
        _bgSwatch.MouseLeftButtonUp += (_, _) => PickBackgroundColor();
        bar2.Children.Add(_bgSwatch);
        bar2.Children.Add(Btn("Image…", PickBackgroundImage, "Background image"));
        _bgFit.SelectionChanged += (_, _) =>
        {
            if (_doc == null || _bgFit.SelectedItem is not string f) return;
            var fit = Enum.Parse<ImageFit>(f);
            if (_doc.Theme.BackgroundFit == fit) return;
            _doc.Edit(() => _doc.Theme.BackgroundFit = fit);
            AfterBackgroundChange();
        };
        bar2.Children.Add(_bgFit);
        bar2.Children.Add(Btn("Video…", PickBackgroundVideo, "Background video (plays on the screen; elements are drawn on top)"));
        bar2.Children.Add(Btn("Clear", ClearBackground, "Remove background image and video"));
        _playVideo.Click += (_, _) => UpdateVideoPreview();
        bar2.Children.Add(_playVideo);
        bar2.Children.Add(_bgInfo);
        bar2.Children.Add(Sep());
        bar2.Children.Add(Label("Align"));
        bar2.Children.Add(Btn("⇤", () => Align(AlignMode.Left), "Align left edges (one element: to the screen)"));
        bar2.Children.Add(Btn("↔", () => Align(AlignMode.CenterH), "Align horizontal centers"));
        bar2.Children.Add(Btn("⇥", () => Align(AlignMode.Right), "Align right edges"));
        bar2.Children.Add(Btn("⤒", () => Align(AlignMode.Top), "Align top edges"));
        bar2.Children.Add(Btn("↕", () => Align(AlignMode.CenterV), "Align vertical centers"));
        bar2.Children.Add(Btn("⤓", () => Align(AlignMode.Bottom), "Align bottom edges"));
        bar2.Children.Add(Btn("Space ↔", () => Distribute(horizontal: true), "Space 3+ elements evenly left to right"));
        bar2.Children.Add(Btn("Space ↕", () => Distribute(horizontal: false), "Space 3+ elements evenly top to bottom"));
        bar2.Children.Add(_snap);
        bar2.Children.Add(_keepAspect);
        bar2.Children.Add(Label("Font size"));
        _fontUnits.SelectedItem = PropertyPanel.FontPoints ? "pt" : "px";
        _fontUnits.SelectionChanged += (_, _) =>
        {
            PropertyPanel.FontPoints = (string)_fontUnits.SelectedItem == "pt";
            FontUnitsChanged?.Invoke(PropertyPanel.FontPoints);
            _props.Rebuild();
        };
        bar2.Children.Add(_fontUnits);
        DockPanel.SetDock(bar2, Dock.Top);
        root.Children.Add(bar2);

        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);

        // ---- left: add buttons + layers
        var left = new DockPanel { Width = 280, Margin = new Thickness(6, 0, 0, 6) };
        var add = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 4) };
        add.Children.Add(Btn("+ Text", () => AddElement(new TextElement { Name = "Text", Text = "Text", Font = new FontSpec { Size = 32 } })));
        add.Children.Add(Btn("+ Value", () => AddElement(new TextElement { Name = "Value", Font = new FontSpec { Size = 40, Bold = true }, Data = new DataBinding { Source = "CPUTEMP" } })));
        add.Children.Add(Btn("+ Image", AddImage));
        add.Children.Add(Btn("+ GIF", AddGif));
        add.Children.Add(Btn("+ Bar", () => AddElement(new BarElement { Name = "Bar", TrackColor = "#33FFFFFF", CornerRadius = 6, Data = new DataBinding { Source = "CPULOAD" } })));
        add.Children.Add(Btn("+ Arc", () => AddElement(new ArcElement { Name = "Arc", StartAngle = 225, Sweep = 270, RoundCaps = true, Diameter = 160, Thickness = 14, TrackColor = "#33FFFFFF", Data = new DataBinding { Source = "CPULOAD" } })));
        add.Children.Add(Btn("+ Needle", AddNeedle));
        add.Children.Add(Btn("+ Chart", () => AddElement(new ChartElement { Name = "Chart", FillColor = "#3300C8FF", BorderColor = "#33FFFFFF", BorderWidth = 1, Data = new DataBinding { Source = "CPULOAD" } })));
        add.Children.Add(Btn("+ Shape", () => AddElement(new ShapeElement { Name = "Shape", CornerRadius = 12, FillColor = "#3300C8FF", StrokeColor = "#00C8FF" }), "Rectangle, ellipse, line, triangle, polygon or star"));
        add.Children.Add(Btn("+ Grid", () => AddElement(new GridElement
        {
            Name = "Text grid",
            Text = "93 21509 585101 2107853\n1853 68417 25403 12201972\n24109 80 31219 24487255\n7 2048 752 30412",
            Font = new FontSpec { Size = 24, Color = "#FF9966" },
            HighlightRows = "4",
            HighlightColor = "#FFFFFF",
        }), "Rows and columns of text in one layer (number panels, tables). Scripts can recolor rows and change cells."));
        add.Children.Add(Btn("+ Weather", () => AddElement(new WeatherIconElement { Name = "Weather icon" }), "Weather icon (set your location in tray → Settings)"));
        DockPanel.SetDock(add, Dock.Top);
        left.Children.Add(add);

        var layerBtns = new UniformGrid { Columns = 8 };
        layerBtns.Children.Add(Btn("▲", () => MoveLayer(+1), "Bring forward"));
        layerBtns.Children.Add(Btn("▼", () => MoveLayer(-1), "Send backward"));
        layerBtns.Children.Add(Btn("👁", ToggleHidden, "Show / hide"));
        layerBtns.Children.Add(Btn("🔒", ToggleLocked, "Lock / unlock: locked elements can't be clicked or moved on the canvas (L)"));
        layerBtns.Children.Add(Btn("📁", GroupSelected, "Group the selected elements into a folder (Ctrl+G)"));
        layerBtns.Children.Add(Btn("⊟", Ungroup, "Take the selected elements out of their group (Ctrl+Shift+G)"));
        layerBtns.Children.Add(Btn("⧉", Duplicate, "Duplicate (Ctrl+D)"));
        layerBtns.Children.Add(Btn("🗑", DeleteSelected, "Delete (Del)"));
        DockPanel.SetDock(layerBtns, Dock.Bottom);
        left.Children.Add(layerBtns);

        _layers.Background = new SolidColorBrush(Color.FromRgb(38, 41, 48));
        _layers.Foreground = Brushes.Gainsboro;
        _layers.SelectionChanged += (_, _) =>
        {
            if (_syncingLayers) return;
            // a group header stands for all of its members
            var picked = _layers.SelectedItems.OfType<ListBoxItem>()
                .SelectMany(i => i.Tag is GroupRef g ? Members(g.Name) : [(Element)i.Tag]).ToList();
            // keep the most recently clicked item as primary
            if (_layers.SelectedItem is ListBoxItem { Tag: Element last } && picked.Remove(last)) picked.Add(last);
            SetSelection(picked, fromLayers: true);
        };
        left.Children.Add(_layers);
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);

        // ---- right: properties
        _props.Width = 340;
        _props.Background = new SolidColorBrush(Color.FromRgb(38, 41, 48));
        _props.Margin = new Thickness(0, 0, 6, 6);
        _props.Edited += () => { Render(); RefreshLayers(); UpdateBackgroundBar(); };
        _props.NaturalSize = e => _renderer?.NaturalSize(e);
        _props.KeepAspect = () => _keepAspect.IsChecked == true;
        _props.ImageAction += OnImageAction;
        DockPanel.SetDock(_props, Dock.Right);
        root.Children.Add(_props);

        // ---- center: canvas
        _surface.Children.Add(_preview);
        _surface.Children.Add(_overlay);
        _overlay.Children.Add(_roundGuide);
        for (int i = 0; i < 4; i++)
        {
            _handles[i] = new Rectangle { Fill = Brushes.White, Stroke = Brushes.DeepSkyBlue, Visibility = Visibility.Collapsed };
            Panel.SetZIndex(_handles[i], 10);
            _overlay.Children.Add(_handles[i]);
        }
        _overlay.MouseLeftButtonDown += OnMouseDown;
        _overlay.MouseMove += OnMouseMove;
        _overlay.MouseLeftButtonUp += OnMouseUp;
        _viewbox.Child = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(70, 75, 85)), BorderThickness = new Thickness(1), Child = _surface };
        _viewbox.SizeChanged += (_, _) => UpdateOverlay();
        var center = new Border { Background = new SolidColorBrush(Color.FromRgb(22, 23, 27)), Child = _viewbox };
        root.Children.Add(center);
        return root;
    }

    private static TextBlock Label(string s) => new() { Text = s, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0), Foreground = Brushes.Gainsboro };
    private static Separator Sep() => new() { Width = 1, Margin = new Thickness(6, 2, 6, 2) };

    private static Button Btn(string text, Action click, string? tip = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(2), Padding = new Thickness(8, 3, 8, 3), ToolTip = tip };
        b.Click += (_, _) => click();
        return b;
    }

    private static string ShortName(DeviceProfile p) => p == DeviceProfile.Case8 ? "Case" : p == DeviceProfile.Round21 ? "AIO" : p.Name;

    // ================================================================== documents

    private void RefreshThemeList(string? select = null)
    {
        Directory.CreateDirectory(AppSettings.ThemesFolder);
        var names = Directory.GetDirectories(AppSettings.ThemesFolder)
            .Where(d => File.Exists(System.IO.Path.Combine(d, "theme.json")))
            .Select(System.IO.Path.GetFileName).OfType<string>()
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        _themeCombo.ItemsSource = names;
        if (select != null) _themeCombo.SelectedItem = select;
    }

    private bool ConfirmDiscard()
    {
        if (_doc is not { Dirty: true }) return true;
        var r = MessageBox.Show(this, $"Save changes to \"{_doc.Theme.Name}\"?", "SamaLcd", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) Save();
        return true;
    }

    private string? _currentName;

    private void OpenTheme(string name)
    {
        if (name == _currentName) return;
        if (!ConfirmDiscard())
        {
            _themeCombo.SelectedItem = _currentName;
            return;
        }
        try
        {
            SetDocument(ThemeDocument.Open(System.IO.Path.Combine(AppSettings.ThemesFolder, name)));
            _currentName = name;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open theme: {ex.Message}", "SamaLcd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetDocument(ThemeDocument doc)
    {
        _doc = doc;
        // preselect the screen this theme is made for (same aspect: square = AIO, wide = case)
        foreach (ComboBoxItem it in _screenCombo.Items)
        {
            if (it.Tag is not DeviceWorker w) continue;
            var (lw, lh) = w.Profile.LogicalSize(w.Settings.Rotation ?? w.Profile.DefaultRotation);
            if (Math.Abs((double)lw / lh - (double)doc.Theme.Width / Math.Max(1, doc.Theme.Height)) < 0.05)
            {
                _screenCombo.SelectedItem = it;
                break;
            }
        }
        doc.Changed += () => { _scriptDirty = true; UpdateTitle(); Render(); };
        doc.Replaced += () =>
        {
            // undo/redo swapped the theme object: rebind renderer and selection by index
            var idx = _sel.Select(e => _layerIndex.TryGetValue(e, out var i) ? i : -1).Where(i => i >= 0).ToList();
            NewRenderer();
            _sel.Clear();
            foreach (var i in idx)
                if (i < _doc!.Theme.Elements.Count) _sel.Add(_doc.Theme.Elements[i]);
            RefreshLayers();
            _props.Show(_doc!, _sel.Count == 1 ? Primary : null);
            UpdateBackgroundBar();
        };
        NewRenderer();
        _sel.Clear();
        RefreshLayers();
        _props.Show(doc, null);
        UpdateTitle();
        UpdateBackgroundBar();
        Render();
    }

    private void NewRenderer()
    {
        _renderer?.Dispose();
        _renderer = new ThemeRenderer(_doc!.Theme);
        _scriptDirty = true;
        UpdateVideoPreview();
    }

    // ================================================================== scripts

    private string? ScriptPath => _doc == null ? null : System.IO.Path.Combine(_doc.Folder, ScriptHost.FileName);

    /// <summary>Renderer to show: the script preview when a script runs, otherwise the plain layout.</summary>
    private ThemeRenderer? ActiveRenderer()
    {
        if (_doc == null || _renderer == null) return null;
        bool want = _runScript.IsChecked == true && _drag == Drag.None && File.Exists(ScriptPath);
        if (!want)
        {
            DisposeScriptPreview();
            return _renderer;
        }
        // reload when the theme was edited or script.js was saved (checked once a second)
        if (Environment.TickCount64 - _scriptCheckTick > 1000)
        {
            _scriptCheckTick = Environment.TickCount64;
            if (File.GetLastWriteTimeUtc(ScriptPath!) != _scriptStamp) _scriptDirty = true;
        }
        if (_scriptDirty || _scriptRenderer == null)
        {
            DisposeScriptPreview();
            _scriptDirty = false;
            _scriptStamp = File.GetLastWriteTimeUtc(ScriptPath!);
            _scriptTheme = JsonSerializer.Deserialize<Theme>(JsonSerializer.Serialize(_doc.Theme, Theme.Json), Theme.Json)!;
            _scriptTheme.Folder = _doc.Folder;
            _scriptRenderer = new ThemeRenderer(_scriptTheme);
            _scriptHost = ScriptHost.TryLoad(_scriptTheme, m => Log.Write($"editor: {m}"));
            _scriptRenderer.Script = _scriptHost;
        }
        return _scriptRenderer;
    }

    private void DisposeScriptPreview()
    {
        _scriptHost?.Dispose();
        _scriptRenderer?.Dispose();
        _scriptHost = null;
        _scriptRenderer = null;
        _scriptTheme = null;
    }

    private void EditScript()
    {
        if (_doc == null || ScriptPath is not string path) return;
        if (!File.Exists(path)) File.WriteAllText(path, ScriptHost.Template);
        _scriptDirty = true;
        // Never "open" a .js file: Windows runs .js files with its script host by default.
        // Use VS Code if installed, otherwise Notepad.
        string? code = FindOnPath("code.cmd");
        var psi = code != null
            ? new System.Diagnostics.ProcessStartInfo(code, $"\"{path}\"") { UseShellExecute = false, CreateNoWindow = true }
            : new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false };
        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex) { MessageBox.Show(this, $"Could not open an editor: {ex.Message}\n\nThe script is at:\n{path}", "SamaLcd"); }
        _status.Text = "Edit and save script.js — the canvas and screens update within a couple of seconds.";
    }

    private static string? FindOnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try
            {
                var f = System.IO.Path.Combine(dir.Trim(), exe);
                if (File.Exists(f)) return f;
            }
            catch { }
        }
        return null;
    }

    private void UpdateTitle()
    {
        if (_doc == null) return;
        Title = $"SamaLcd Theme Editor — {_doc.Theme.Name}{(_doc.Dirty ? " *" : "")}";
    }

    private void NewTheme(int w, int h)
    {
        if (!ConfirmDiscard()) return;
        var name = Prompt.Ask(this, "New theme", "Name:", w == h ? "My AIO theme" : "My case theme");
        if (string.IsNullOrWhiteSpace(name)) return;
        var folder = UniqueFolder(name);
        var doc = ThemeDocument.CreateNew(folder, System.IO.Path.GetFileName(folder), w, h);
        _currentName = System.IO.Path.GetFileName(folder);
        SetDocument(doc);
        RefreshThemeList(_currentName);
    }

    private static string UniqueFolder(string name)
    {
        string safe = new string(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        string folder = System.IO.Path.Combine(AppSettings.ThemesFolder, safe);
        int n = 2;
        while (Directory.Exists(folder)) folder = System.IO.Path.Combine(AppSettings.ThemesFolder, $"{safe} ({n++})");
        return folder;
    }

    private void Save()
    {
        if (_doc == null) return;
        try
        {
            _doc.Save();
            ReloadScreensUsing(System.IO.Path.GetFileName(_doc.Folder));
            _status.Text = $"Saved {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Save failed: {ex.Message}", "SamaLcd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveAs()
    {
        if (_doc == null) return;
        var name = Prompt.Ask(this, "Save theme as", "Name:", _doc.Theme.Name + " copy");
        if (string.IsNullOrWhiteSpace(name)) return;
        var folder = UniqueFolder(name);
        _doc.Theme.Name = System.IO.Path.GetFileName(folder);
        _doc.SaveAs(folder);
        _currentName = System.IO.Path.GetFileName(folder);
        RefreshThemeList(_currentName);
    }

    private void DeleteTheme()
    {
        if (_doc == null) return;
        string folderName = System.IO.Path.GetFileName(_doc.Folder);
        var users = _workers().Where(w => w.Settings.Content == ContentKind.Theme && w.Settings.Theme == folderName).ToList();
        string msg = $"Delete the theme \"{_doc.Theme.Name}\" and all its files?";
        if (users.Count > 0)
            msg += $"\n\nIt is currently shown on {string.Join(" and ", users.Select(u => ShortName(u.Profile)))}, which will switch to the clock.";
        msg += "\n\nThis cannot be undone.";
        if (MessageBox.Show(this, msg, "Delete theme", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        foreach (var w in users) _showClock(w);
        // release anything that may hold files in the folder (video preview, decoded images)
        _video?.Dispose();
        _video = null;
        _videoKey = null;
        _renderer?.Dispose();
        _renderer = null;
        string folder = _doc.Folder;
        _doc = null;
        _currentName = null;
        _sel.Clear();
        try
        {
            Directory.Delete(folder, recursive: true);
            _status.Text = $"Deleted {folderName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not delete all files: {ex.Message}", "SamaLcd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        RefreshThemeList();
        if (_themeCombo.Items.Count > 0) _themeCombo.SelectedIndex = 0;
    }

    private void ReloadScreensUsing(string themeName)
    {
        foreach (var w in _workers())
            if (w.Settings.Content == ContentKind.Theme && w.Settings.Theme == themeName)
                w.ApplySettings();
    }

    private void ApplyToScreen()
    {
        if (_doc == null || _screenCombo.SelectedItem is not ComboBoxItem { Tag: DeviceWorker w }) return;
        Save();
        _assignTheme(w, System.IO.Path.GetFileName(_doc.Folder));
        _status.Text = $"Showing \"{_doc.Theme.Name}\" on {ShortName(w.Profile)}";
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscard()) { e.Cancel = true; return; }
        _timer.Stop();
        DisposeScriptPreview();
        _video?.Dispose();
        _videoFrame?.Dispose();
        _renderer?.Dispose();
    }

    // ================================================================== background

    /// <summary>(Re)start or stop the canvas video preview to match the theme's background video.</summary>
    private void UpdateVideoPreview()
    {
        var t = _doc?.Theme;
        string? file = t?.Resolve(t.BackgroundVideo);
        bool want = t != null && file != null && _playVideo.IsChecked == true;
        // SAMA's case videos are stored rotated for the panel; the preview turns them back upright
        bool upright = t != null && t.BackgroundVideoPanelNative && t.Width > t.Height;
        string? key = want ? $"{file}|{t!.Width}x{t.Height}|{upright}" : null;
        if (key == _videoKey) return;
        _video?.Dispose();
        _video = null;
        _videoKey = key;
        _videoFrame?.Dispose();
        _videoFrame = null;
        _videoVersion = -1;
        if (_renderer != null) _renderer.BackgroundFrame = null;
        if (want)
        {
            _video = VideoPreview.TryStart(file, t!.Width, t.Height, upright);
            if (_video == null) _status.Text = "Video preview needs ffmpeg (the screens still play the video).";
        }
    }

    private void UpdateBackgroundBar()
    {
        if (_doc == null) return;
        UpdateVideoPreview();
        var t = _doc.Theme;
        var c = ThemeRenderer.Color(t.Background);
        _bgSwatch.Background = new SolidColorBrush(Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
        _bgFit.SelectedItem = t.BackgroundFit.ToString();
        _bgInfo.Text = t.BackgroundVideo != null ? $"video: {System.IO.Path.GetFileName(t.BackgroundVideo)}"
                     : t.BackgroundImage != null ? $"image: {System.IO.Path.GetFileName(t.BackgroundImage)}"
                     : "color only";
    }

    private void PickBackgroundColor()
    {
        if (_doc == null || ColorPicker.Pick(this, _doc.Theme.Background, allowAlpha: false) is not string c) return;
        _doc.Edit(() => _doc.Theme.Background = c);
        AfterBackgroundChange();
    }

    private void PickBackgroundImage()
    {
        if (_doc == null || PickFile("Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*") is not string f) return;
        var rel = _doc.ImportAsset(f, "images");
        _doc.Edit(() =>
        {
            _doc.Theme.BackgroundImage = rel;
            _doc.Theme.BackgroundFit = ImageFit.Fill; // photos rarely match the screen shape exactly
        });
        AfterBackgroundChange();
    }

    private void PickBackgroundVideo()
    {
        if (_doc == null || PickFile("Videos|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.gif|All files|*.*") is not string f) return;
        var rel = _doc.ImportAsset(f, "video");
        _doc.Edit(() =>
        {
            _doc.Theme.BackgroundVideo = rel;
            _doc.Theme.BackgroundVideoPanelNative = false; // our own videos get converted for the screen
        });
        AfterBackgroundChange();
        _status.Text = "The video is converted and uploaded to the screen when the theme is shown (first time takes a moment). The editor shows the background image/color.";
    }

    private void ClearBackground()
    {
        if (_doc == null) return;
        _doc.Edit(() =>
        {
            _doc.Theme.BackgroundImage = null;
            _doc.Theme.BackgroundVideo = null;
            _doc.Theme.BackgroundVideoPanelNative = false;
        });
        AfterBackgroundChange();
    }

    private void AfterBackgroundChange()
    {
        _renderer?.ClearCache();
        UpdateBackgroundBar();
        if (_sel.Count == 0) _props.Rebuild();
        Render();
    }

    // ================================================================== rendering

    private void Render()
    {
        if (_doc == null || _renderer == null) return;
        var t = _doc.Theme;
        int w = Math.Max(1, t.Width), h = Math.Max(1, t.Height);
        if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            _preview.Source = _bitmap;
            _surface.Width = w;
            _surface.Height = h;
        }
        var active = ActiveRenderer() ?? _renderer;
        _bitmap.Lock();
        try
        {
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, _bitmap.BackBuffer, _bitmap.BackBufferStride);
            active.OverlayOnly = false;
            if (_video != null && _video.TryGetFrame(ref _videoVersion, out var frame) && frame != null)
            {
                var vinfo = new SKImageInfo(_video.Width, _video.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var img = SKImage.FromPixelCopy(vinfo, frame);
                _videoFrame?.Dispose();
                _videoFrame = img;
            }
            active.BackgroundFrame = _video != null ? _videoFrame : null;
            active.Render(surface.Canvas, w, h, Services.Sensors, DateTime.Now);
            if (_scriptHost?.LastError is string err) _status.Text = $"Script error ({err})";
            surface.Canvas.Flush();
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
        }
        finally
        {
            _bitmap.Unlock();
        }
        UpdateOverlay();
    }

    private double Scale()
    {
        var t = _doc?.Theme;
        return t != null && _viewbox.ActualWidth > 0 && t.Width > 0 ? Math.Max(0.05, (_viewbox.ActualWidth - 2) / t.Width) : 1;
    }

    private void UpdateOverlay()
    {
        if (_doc == null || _renderer == null) return;
        var t = _doc.Theme;
        double scale = Scale();
        _roundGuide.Visibility = t.Width == t.Height && _guide.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _roundGuide.Width = t.Width;
        _roundGuide.Height = t.Height;
        _roundGuide.StrokeThickness = 2 / scale;

        _sel.RemoveAll(e => !t.Elements.Contains(e));
        var now = DateTime.Now;

        // one dashed rectangle per selected element
        while (_selRects.Count < _sel.Count)
        {
            var r = new Rectangle { Stroke = Brushes.DeepSkyBlue, IsHitTestVisible = false };
            _selRects.Add(r);
            _overlay.Children.Add(r);
        }
        for (int i = 0; i < _selRects.Count; i++)
        {
            var r = _selRects[i];
            if (i >= _sel.Count) { r.Visibility = Visibility.Collapsed; continue; }
            var b = _renderer.Bounds(_sel[i], Services.Sensors, now);
            r.Visibility = Visibility.Visible;
            r.Stroke = _sel[i].Locked ? Brushes.Gray : _sel[i] == Primary ? Brushes.DeepSkyBlue : Brushes.LightSkyBlue;
            r.StrokeThickness = 1.5 / scale;
            r.StrokeDashArray = [4, 3];
            Canvas.SetLeft(r, b.Left);
            Canvas.SetTop(r, b.Top);
            r.Width = Math.Max(1, b.Width);
            r.Height = Math.Max(1, b.Height);
        }

        // resize handles only for a single, resizable element
        bool handles = _sel.Count == 1 && Primary is not NeedleElement && !Primary!.Locked;
        var pb = handles ? _renderer.Bounds(Primary!, Services.Sensors, now) : SKRect.Empty;
        double hs = 9 / scale;
        var corners = Corners(pb);
        for (int i = 0; i < 4; i++)
        {
            var hnd = _handles[i];
            hnd.Visibility = handles ? Visibility.Visible : Visibility.Collapsed;
            hnd.Width = hnd.Height = hs;
            hnd.StrokeThickness = 1 / scale;
            Canvas.SetLeft(hnd, corners[i].X - hs / 2);
            Canvas.SetTop(hnd, corners[i].Y - hs / 2);
        }

        // snapping guide lines
        while (_guides.Count < _activeGuides.Count)
        {
            var l = new Line { Stroke = Brushes.Magenta, IsHitTestVisible = false };
            Panel.SetZIndex(l, 5);
            _guides.Add(l);
            _overlay.Children.Add(l);
        }
        for (int i = 0; i < _guides.Count; i++)
        {
            var l = _guides[i];
            if (i >= _activeGuides.Count) { l.Visibility = Visibility.Collapsed; continue; }
            var (vertical, pos) = _activeGuides[i];
            l.Visibility = Visibility.Visible;
            l.StrokeThickness = 1 / scale;
            if (vertical) { l.X1 = l.X2 = pos; l.Y1 = 0; l.Y2 = t.Height; }
            else { l.Y1 = l.Y2 = pos; l.X1 = 0; l.X2 = t.Width; }
        }
    }

    private static Point[] Corners(SKRect b) =>
        [new(b.Left, b.Top), new(b.Right, b.Top), new(b.Left, b.Bottom), new(b.Right, b.Bottom)];

    // ================================================================== selection & layers

    private readonly Dictionary<Element, int> _layerIndex = new(ReferenceEqualityComparer.Instance);

    private void SetSelection(IEnumerable<Element> elements, bool fromLayers = false)
    {
        _sel.Clear();
        _sel.AddRange(elements.Distinct());
        _props.Show(_doc!, _sel.Count == 1 ? Primary : null);
        if (_sel.Count > 1) _status.Text = $"{_sel.Count} elements selected — drag to move together, or use Align";
        if (!fromLayers) SyncLayerSelection();
        UpdateOverlay();
    }

    private void SyncLayerSelection()
    {
        _syncingLayers = true;
        _layers.SelectedItems.Clear();
        foreach (ListBoxItem it in _layers.Items)
        {
            if (IsSelectedItem(it))
            {
                _layers.SelectedItems.Add(it);
                if (it.Tag == Primary) it.BringIntoView();
            }
        }
        _syncingLayers = false;
    }

    // ================================================================== groups & locking

    /// <summary>Layer-list tag for a group header.</summary>
    private sealed record GroupRef(string Name);

    /// <summary>Groups folded shut in the layer list (editor session only).</summary>
    private readonly HashSet<string> _collapsed = [];

    private List<Element> Members(string group) =>
        _doc?.Theme.Elements.Where(e => e.Group == group).ToList() ?? [];

    /// <summary>An element item is selected when its element is; a header when all its members are.</summary>
    private bool IsSelectedItem(ListBoxItem it) => it.Tag switch
    {
        Element e => _sel.Contains(e),
        GroupRef g => Members(g.Name) is { Count: > 0 } m && m.All(_sel.Contains),
        _ => false,
    };

    private void RefreshLayers()
    {
        if (_doc == null) return;
        _syncingLayers = true;
        _layers.Items.Clear();
        _layerIndex.Clear();
        var list = _doc.Theme.Elements;
        for (int i = 0; i < list.Count; i++) _layerIndex[list[i]] = i;
        var shownGroups = new HashSet<string>();
        // top-most first; a group is listed where its top-most member is
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var e = list[i];
            if (e.Group is not string g)
            {
                AddLayerItem(e, 0);
                continue;
            }
            if (!shownGroups.Add(g)) continue;
            var members = list.Where(x => x.Group == g).Reverse().ToList();
            AddGroupHeader(g, members);
            if (!_collapsed.Contains(g))
                foreach (var m in members) AddLayerItem(m, 18);
        }
        foreach (ListBoxItem it in _layers.Items)
            if (IsSelectedItem(it)) _layers.SelectedItems.Add(it);
        _syncingLayers = false;
    }

    private void AddLayerItem(Element e, double indent)
    {
        string label = e.Name is { Length: > 0 } n ? n : PropertyPanel.TypeLabel(e);
        _layers.Items.Add(new ListBoxItem
        {
            Content = $"{(e.Locked ? "🔒 " : "")}{(e.Hidden ? "◌ " : "")}{label}  · {PropertyPanel.TypeLabel(e)}",
            Tag = e,
            Opacity = e.Hidden ? 0.5 : 1,
            Padding = new Thickness(4 + indent, 1, 4, 1),
        });
    }

    private void AddGroupHeader(string name, List<Element> members)
    {
        bool collapsed = _collapsed.Contains(name);
        var arrow = new TextBlock
        {
            Text = collapsed ? "▸" : "▾",
            Width = 16,
            Cursor = Cursors.Hand,
            ToolTip = collapsed ? "Expand" : "Collapse",
        };
        // the arrow folds the group without changing the selection
        arrow.MouseLeftButtonDown += (_, ev) =>
        {
            if (!_collapsed.Remove(name)) _collapsed.Add(name);
            ev.Handled = true;
            RefreshLayers();
        };
        bool locked = members.All(m => m.Locked), hidden = members.All(m => m.Hidden);
        var text = new TextBlock
        {
            Text = $"📁 {(locked ? "🔒 " : "")}{name}  ({members.Count})",
            FontWeight = FontWeights.SemiBold,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(arrow);
        row.Children.Add(text);
        var item = new ListBoxItem
        {
            Content = row,
            Tag = new GroupRef(name),
            Opacity = hidden ? 0.5 : 1,
            Background = new SolidColorBrush(Color.FromRgb(48, 52, 62)),
            ToolTip = "Click to select the whole group, double-click to rename",
        };
        item.MouseDoubleClick += (_, ev) => { RenameGroup(name); ev.Handled = true; };
        _layers.Items.Add(item);
    }

    private void GroupSelected()
    {
        if (_doc == null || _sel.Count == 0) return;
        var existing = _sel.Select(e => e.Group).OfType<string>().Distinct().ToList();
        string suggestion = existing.Count == 1 ? existing[0] : NewGroupName();
        if (Prompt.Ask(this, "Group", "Group name (an existing name adds to that group):", suggestion) is not { Length: > 0 } name) return;
        var members = _sel.ToList();
        _doc.Edit(() => { foreach (var e in members) e.Group = name; });
        _collapsed.Remove(name);
        RefreshLayers();
        SetSelection(members);
        _status.Text = $"Grouped {members.Count} elements as \"{name}\". Click the folder to select them all; double-click an element on the canvas to pick it alone.";
    }

    private string NewGroupName()
    {
        var used = _doc!.Theme.Elements.Select(e => e.Group).OfType<string>().ToHashSet();
        int n = 1;
        while (used.Contains($"Group {n}")) n++;
        return $"Group {n}";
    }

    private void Ungroup()
    {
        if (_doc == null || !_sel.Any(e => e.Group != null)) return;
        var members = _sel.ToList();
        _doc.Edit(() => { foreach (var e in members) e.Group = null; });
        RefreshLayers();
        SetSelection(members);
    }

    private void RenameGroup(string old)
    {
        if (_doc == null || Prompt.Ask(this, "Rename group", "Group name:", old) is not { Length: > 0 } name || name == old) return;
        _doc.Edit(() => { foreach (var e in _doc.Theme.Elements.Where(e => e.Group == old)) e.Group = name; });
        if (_collapsed.Remove(old)) _collapsed.Add(name);
        RefreshLayers();
    }

    private void ToggleLocked()
    {
        if (_doc == null || _sel.Count == 0) return;
        bool lockIt = !_sel.All(e => e.Locked);
        _doc.Edit(() => { foreach (var e in _sel) e.Locked = lockIt; });
        RefreshLayers();
        UpdateOverlay();
        _props.Rebuild();
        _status.Text = lockIt ? "Locked: can't be clicked or moved on the canvas (select it in the layer list to edit or unlock)" : "Unlocked";
    }

    /// <summary>Selected elements that canvas moves, nudges and alignment may change.</summary>
    private List<Element> Movable => _sel.Where(e => !e.Locked).ToList();

    private void AddElement(Element e)
    {
        if (_doc == null) return;
        var t = _doc.Theme;
        // place new elements in the middle of the screen
        switch (e)
        {
            case TextElement te: te.X = t.Width / 2f; te.Y = t.Height / 2f - 20; te.Align = TextAlign.Center; break;
            case BarElement be: be.Width = Math.Min(300, t.Width * 0.6f); be.Height = 14; be.X = (t.Width - be.Width) / 2; be.Y = t.Height / 2f; break;
            case ArcElement ae: ae.X = (t.Width - ae.Diameter) / 2; ae.Y = (t.Height - ae.Diameter) / 2; break;
            case ChartElement ce: ce.Width = Math.Min(300, t.Width * 0.6f); ce.Height = 80; ce.X = (t.Width - ce.Width) / 2; ce.Y = t.Height / 2f; break;
            case NeedleElement ne: ne.PivotX = t.Width / 2f; ne.PivotY = t.Height / 2f; break;
            case ShapeElement se: se.X = (t.Width - se.Width) / 2; se.Y = (t.Height - se.Height) / 2; break;
            default: e.X = t.Width / 4f; e.Y = t.Height / 4f; break;
        }
        _doc.Edit(() => t.Elements.Add(e));
        RefreshLayers();
        SetSelection([e]);
    }

    private static string? PickFile(string filter)
    {
        using var dlg = new WinForms.OpenFileDialog { Filter = filter };
        return dlg.ShowDialog() == WinForms.DialogResult.OK ? dlg.FileName : null;
    }

    private void AddImage()
    {
        if (_doc == null || PickFile("Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*") is not string f) return;
        AddElement(new ImageElement { Name = System.IO.Path.GetFileNameWithoutExtension(f), Image = _doc.ImportAsset(f, "images") });
    }

    private void AddGif()
    {
        if (_doc == null || PickFile("Animations|*.gif;*.webp|All files|*.*") is not string f) return;
        AddElement(new AnimationElement { Name = System.IO.Path.GetFileNameWithoutExtension(f), Source = _doc.ImportAsset(f, "images") });
    }

    private void AddNeedle()
    {
        if (_doc == null || PickFile("Needle image (pointing up)|*.png;*.webp|All files|*.*") is not string f) return;
        AddElement(new NeedleElement
        {
            Name = "Needle",
            Image = _doc.ImportAsset(f, "images"),
            AngleMin = -120,
            AngleMax = 120,
            Data = new DataBinding { Source = "CPULOAD" },
        });
    }

    private void MoveLayer(int dir)
    {
        if (_doc == null || _sel.Count == 0) return;
        var list = _doc.Theme.Elements;
        var groups = _sel.Select(e => e.Group).Distinct().ToList();
        if (groups is [string g] && !Members(g).All(_sel.Contains))
        {
            // part of one group: reorder inside the group only
            var ordered = _sel.OrderBy(e => list.IndexOf(e) * -dir).ToList();
            _doc.Edit(() =>
            {
                foreach (var e in ordered)
                {
                    int i = list.IndexOf(e), j = i + dir;
                    if (i < 0 || j < 0 || j >= list.Count || list[j].Group != g || _sel.Contains(list[j])) continue;
                    list.RemoveAt(i);
                    list.Insert(j, e);
                }
            });
        }
        else
        {
            // whole groups and loose elements move as blocks, stepping over neighbouring blocks
            var units = new List<List<Element>>();
            foreach (var e in list)
            {
                if (e.Group != null && units.Count > 0 && units[^1][0].Group == e.Group) units[^1].Add(e);
                else units.Add([e]);
            }
            var picked = units.Where(u => u.Any(_sel.Contains)).ToList();
            _doc.Edit(() =>
            {
                foreach (var u in picked.OrderBy(u => units.IndexOf(u) * -dir))
                {
                    int i = units.IndexOf(u), j = i + dir;
                    if (j < 0 || j >= units.Count || picked.Contains(units[j])) continue;
                    units.RemoveAt(i);
                    units.Insert(j, u);
                }
                list.Clear();
                list.AddRange(units.SelectMany(u => u));
            });
        }
        RefreshLayers();
    }

    private void ToggleHidden()
    {
        if (_doc == null || _sel.Count == 0) return;
        bool hide = !_sel.All(e => e.Hidden);
        _doc.Edit(() => { foreach (var e in _sel) e.Hidden = hide; });
        RefreshLayers();
        _props.Rebuild();
    }

    private void Duplicate()
    {
        if (_doc == null || _sel.Count == 0) return;
        var list = _doc.Theme.Elements;
        var copies = new List<Element>();
        // copying a whole group makes a new group; copying some members keeps them in their group
        var renamed = new Dictionary<string, string>();
        foreach (var g in _sel.Select(e => e.Group).OfType<string>().Distinct())
        {
            if (!Members(g).All(_sel.Contains)) continue;
            string name = g + " copy";
            for (int n = 2; list.Any(e => e.Group == name); n++) name = $"{g} copy {n}";
            renamed[g] = name;
        }
        _doc.Edit(() =>
        {
            foreach (var e in _sel.OrderBy(list.IndexOf).ToList())
            {
                var copy = JsonSerializer.Deserialize<Element>(JsonSerializer.Serialize(e, Theme.Json), Theme.Json)!;
                if (copy.Group != null && renamed.TryGetValue(copy.Group, out var ng)) copy.Group = ng;
                copy.Name = (copy.Name ?? "Copy") + " copy";
                Offset(copy, 10, 10);
                list.Insert(list.IndexOf(e) + 1, copy);
                copies.Add(copy);
            }
        });
        RefreshLayers();
        SetSelection(copies);
    }

    private void DeleteSelected()
    {
        if (_doc == null || _sel.Count == 0) return;
        var doomed = _sel.ToList();
        _doc.Edit(() => { foreach (var e in doomed) _doc.Theme.Elements.Remove(e); });
        SetSelection([]);
        RefreshLayers();
    }

    // ================================================================== alignment

    private enum AlignMode { Left, CenterH, Right, Top, CenterV, Bottom }

    private void Align(AlignMode mode)
    {
        var movable = Movable;
        if (_doc == null || _renderer == null || movable.Count == 0) return;
        var now = DateTime.Now;
        var bounds = movable.ToDictionary(e => e, e => _renderer.Bounds(e, Services.Sensors, now));
        // one element: align to the screen; several: align to their combined bounds
        var r = movable.Count == 1 ? new SKRect(0, 0, _doc.Theme.Width, _doc.Theme.Height) : Union(bounds.Values);
        _doc.Edit(() =>
        {
            foreach (var (e, b) in bounds)
            {
                float dx = 0, dy = 0;
                switch (mode)
                {
                    case AlignMode.Left: dx = r.Left - b.Left; break;
                    case AlignMode.CenterH: dx = r.MidX - b.MidX; break;
                    case AlignMode.Right: dx = r.Right - b.Right; break;
                    case AlignMode.Top: dy = r.Top - b.Top; break;
                    case AlignMode.CenterV: dy = r.MidY - b.MidY; break;
                    case AlignMode.Bottom: dy = r.Bottom - b.Bottom; break;
                }
                Offset(e, MathF.Round(dx), MathF.Round(dy));
            }
        });
        _props.Rebuild();
    }

    private void Distribute(bool horizontal)
    {
        if (_doc == null || _renderer == null) return;
        var movable = Movable;
        if (movable.Count < 3)
        {
            _status.Text = "Select 3 or more elements (Ctrl+click) to space them evenly";
            return;
        }
        var now = DateTime.Now;
        var items = movable.Select(e => (e, b: _renderer.Bounds(e, Services.Sensors, now)))
            .OrderBy(x => horizontal ? x.b.MidX : x.b.MidY).ToList();
        float first = horizontal ? items[0].b.MidX : items[0].b.MidY;
        float last = horizontal ? items[^1].b.MidX : items[^1].b.MidY;
        float step = (last - first) / (items.Count - 1);
        _doc.Edit(() =>
        {
            for (int i = 1; i < items.Count - 1; i++)
            {
                float target = first + step * i;
                float cur = horizontal ? items[i].b.MidX : items[i].b.MidY;
                float d = MathF.Round(target - cur);
                Offset(items[i].e, horizontal ? d : 0, horizontal ? 0 : d);
            }
        });
        _props.Rebuild();
    }

    private static SKRect Union(IEnumerable<SKRect> rects)
    {
        var list = rects.ToList();
        return new SKRect(list.Min(r => r.Left), list.Min(r => r.Top), list.Max(r => r.Right), list.Max(r => r.Bottom));
    }

    // ================================================================== image fitting

    private void OnImageAction(Element e, string action)
    {
        if (_doc == null || _renderer == null) return;
        var nat = _renderer.NaturalSize(e);
        var t = _doc.Theme;
        var screen = new SKRect(0, 0, t.Width, t.Height);
        var cur = _renderer.Bounds(e, Services.Sensors, DateTime.Now);
        SKRect? r = action switch
        {
            "fit" when nat is var (w, h) => ThemeRenderer.FitRect(w, h, screen, ImageFit.Fit),
            "fill" when nat is var (w, h) => ThemeRenderer.FitRect(w, h, screen, ImageFit.Fill),
            "stretch" => screen,
            "center" => SKRect.Create((t.Width - cur.Width) / 2, (t.Height - cur.Height) / 2, cur.Width, cur.Height),
            _ => null,
        };
        _doc.Edit(() =>
        {
            if (action == "original")
            {
                if (e is ImageElement i) { i.Width = null; i.Height = null; }
                if (e is AnimationElement a) { a.Width = null; a.Height = null; }
                return;
            }
            if (r is not SKRect rect) return;
            float x = MathF.Round(rect.Left), y = MathF.Round(rect.Top), w2 = MathF.Round(rect.Width), h2 = MathF.Round(rect.Height);
            switch (e)
            {
                case ImageElement i: i.X = x; i.Y = y; i.Width = w2; i.Height = h2; break;
                case AnimationElement a: a.X = x; a.Y = y; a.Width = w2; a.Height = h2; break;
            }
        });
        _props.Rebuild();
        _status.Text = Describe(e);
    }

    // ================================================================== snapping

    private const double SnapPixels = 7; // on-screen distance

    /// <summary>Candidate lines: screen edges/center and edges/centers of elements not being dragged.</summary>
    private (List<float> X, List<float> Y) SnapTargets()
    {
        var t = _doc!.Theme;
        var xs = new List<float> { 0, t.Width / 2f, t.Width };
        var ys = new List<float> { 0, t.Height / 2f, t.Height };
        var now = DateTime.Now;
        foreach (var e in t.Elements)
        {
            if (e.Hidden || _sel.Contains(e)) continue;
            var b = _renderer!.Bounds(e, Services.Sensors, now);
            // skip full-screen layers (backgrounds) - their edges are the screen edges anyway
            if (b.Width >= t.Width - 1 && b.Height >= t.Height - 1) continue;
            xs.AddRange([b.Left, b.MidX, b.Right]);
            ys.AddRange([b.Top, b.MidY, b.Bottom]);
        }
        return (xs, ys);
    }

    /// <summary>Best adjustment so one of <paramref name="mine"/> lands on a target; records the guide.</summary>
    private float Snap(IEnumerable<float> mine, List<float> targets, bool vertical)
    {
        double limit = SnapPixels / Scale();
        float best = 0;
        double bestDist = limit + 1;
        float guide = 0;
        foreach (var m in mine)
            foreach (var t in targets)
            {
                double d = Math.Abs(t - m);
                if (d < bestDist) { bestDist = d; best = t - m; guide = t; }
            }
        if (bestDist > limit) return 0;
        _activeGuides.Add((vertical, guide));
        return best;
    }

    private bool SnapEnabled => _snap.IsChecked == true && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

    // ================================================================== mouse

    private static void Offset(Element e, float dx, float dy)
    {
        if (e is NeedleElement n) { n.PivotX += dx; n.PivotY += dy; }
        else { e.X += dx; e.Y += dy; }
    }

    private Element? HitTest(Point p)
    {
        if (_doc == null || _renderer == null) return null;
        var now = DateTime.Now;
        for (int i = _doc.Theme.Elements.Count - 1; i >= 0; i--)
        {
            var e = _doc.Theme.Elements[i];
            if (e.Hidden || e.Locked) continue;
            var b = _renderer.Bounds(e, Services.Sensors, now);
            b.Inflate(Math.Max(0, 4 - b.Width / 2), Math.Max(0, 4 - b.Height / 2)); // slack for tiny elements
            if (b.Contains((float)p.X, (float)p.Y)) return e;
        }
        return null;
    }

    private bool InsideSelection(Point p)
    {
        var now = DateTime.Now;
        return _sel.Any(e => !e.Hidden && !e.Locked && _renderer!.Bounds(e, Services.Sensors, now).Contains((float)p.X, (float)p.Y));
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_doc == null || _renderer == null) return;
        Focus();
        var p = e.GetPosition(_overlay);
        for (int i = 0; i < 4; i++)
        {
            if (_handles[i].Visibility == Visibility.Visible && _handles[i].IsMouseOver)
            {
                StartDrag(Drag.Resize, p, i);
                e.Handled = true;
                return;
            }
        }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var hit = HitTest(p);
        if (ctrl)
        {
            // add / remove from the selection
            if (hit != null)
            {
                var next = _sel.ToList();
                if (!next.Remove(hit)) next.Add(hit);
                SetSelection(next);
            }
        }
        else if (e.ClickCount == 2 && hit != null)
        {
            // double-click: just this element, even inside a group
            SetSelection([hit]);
        }
        else if (!InsideSelection(p))
        {
            SetSelection(hit != null ? PickWithGroup(hit) : []);
        }
        if (_sel.Count > 0 && (InsideSelection(p) || hit != null)) StartDrag(Drag.Move, p, -1);
        e.Handled = true;
    }

    /// <summary>A click on a grouped element selects its whole group, unless you're already working
    /// inside that group (one of its members picked on its own), then just the clicked element.</summary>
    private List<Element> PickWithGroup(Element hit)
    {
        if (hit.Group is not string g) return [hit];
        var members = Members(g).Where(m => !m.Hidden && !m.Locked).ToList();
        bool insideGroup = _sel.Count > 0 && _sel.All(s => s.Group == g) && !members.All(_sel.Contains);
        if (insideGroup) return [hit];
        // clicked element last = primary
        members.Remove(hit);
        members.Add(hit);
        return members;
    }

    private void StartDrag(Drag kind, Point p, int handle)
    {
        _drag = kind;
        _handle = handle;
        _dragStart = p;
        var now = DateTime.Now;
        if (Movable.Count == 0) return; // everything selected is locked
        _startBounds = Union(Movable.Select(x => _renderer!.Bounds(x, Services.Sensors, now)));
        _startJson = _sel.ToDictionary(x => x, x => JsonSerializer.Serialize(x, Theme.Json), ReferenceEqualityComparer.Instance as IEqualityComparer<Element>);
        _dragChanged = false;
        _overlay.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == Drag.None || _sel.Count == 0 || _doc == null) return;
        var p = e.GetPosition(_overlay);
        float dx = (float)(p.X - _dragStart.X), dy = (float)(p.Y - _dragStart.Y);
        if (!_dragChanged)
        {
            if (Math.Abs(dx) * Scale() < 3 && Math.Abs(dy) * Scale() < 3) return;
            _doc.BeginChange(); // snapshot of the state before the drag
            _dragChanged = true;
        }
        _activeGuides.Clear();
        var b = _startBounds;
        if (_drag == Drag.Move)
        {
            if (SnapEnabled)
            {
                var (xs, ys) = SnapTargets();
                dx += Snap([b.Left + dx, b.MidX + dx, b.Right + dx], xs, vertical: true);
                dy += Snap([b.Top + dy, b.MidY + dy, b.Bottom + dy], ys, vertical: false);
            }
            dx = MathF.Round(dx);
            dy = MathF.Round(dy);
            foreach (var el in Movable)
            {
                var orig = JsonSerializer.Deserialize<Element>(_startJson[el], Theme.Json)!;
                CopyGeometry(orig, el);
                Offset(el, dx, dy);
            }
            _status.Text = _sel.Count == 1 ? Describe(_sel[0]) : $"moved {dx:0}, {dy:0}";
        }
        else
        {
            float l = b.Left, t = b.Top, r = b.Right, btm = b.Bottom;
            if (_handle is 0 or 2) l += dx; else r += dx;
            if (_handle is 0 or 1) t += dy; else btm += dy;
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            bool isImage = _sel[0] is ImageElement or AnimationElement;
            bool keepAspect = (isImage ? (_keepAspect.IsChecked == true) != shift : shift) && b.Width > 0 && b.Height > 0;
            if (SnapEnabled && !keepAspect)
            {
                var (xs, ys) = SnapTargets();
                if (_handle is 0 or 2) l += Snap([l], xs, true); else r += Snap([r], xs, true);
                if (_handle is 0 or 1) t += Snap([t], ys, false); else btm += Snap([btm], ys, false);
            }
            if (keepAspect)
            {
                float s = Math.Max((r - l) / b.Width, (btm - t) / b.Height);
                if (_handle is 0 or 2) l = r - b.Width * s; else r = l + b.Width * s;
                if (_handle is 0 or 1) t = btm - b.Height * s; else btm = t + b.Height * s;
            }
            var el = _sel[0];
            var orig = JsonSerializer.Deserialize<Element>(_startJson[el], Theme.Json)!;
            var rect = new SKRect(MathF.Round(Math.Min(l, r)), MathF.Round(Math.Min(t, btm)), MathF.Round(Math.Max(l, r)), MathF.Round(Math.Max(t, btm)));
            ApplyResize(orig, el, rect, b);
            _status.Text = Describe(el);
        }
        Render();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == Drag.None) return;
        _overlay.ReleaseMouseCapture();
        _drag = Drag.None;
        _activeGuides.Clear();
        UpdateOverlay();
        if (_dragChanged)
        {
            _doc!.EndChange();
            _props.Rebuild();
        }
    }

    private static void CopyGeometry(Element from, Element to)
    {
        to.X = from.X;
        to.Y = from.Y;
        if (from is NeedleElement fn && to is NeedleElement tn) { tn.PivotX = fn.PivotX; tn.PivotY = fn.PivotY; }
    }

    private static void ApplyResize(Element orig, Element e, SKRect r, SKRect startBounds)
    {
        float w = Math.Max(2, r.Width), h = Math.Max(2, r.Height);
        switch (e)
        {
            case ImageElement i: i.X = r.Left; i.Y = r.Top; i.Width = w; i.Height = h; break;
            case AnimationElement a: a.X = r.Left; a.Y = r.Top; a.Width = w; a.Height = h; break;
            case BarElement b: b.X = r.Left; b.Y = r.Top; b.Width = w; b.Height = h; break;
            case ChartElement c: c.X = r.Left; c.Y = r.Top; c.Width = w; c.Height = h; break;
            case ArcElement a:
                a.X = r.Left; a.Y = r.Top; a.Diameter = Math.Max(w, h);
                break;
            case WeatherIconElement wi:
                wi.X = r.Left; wi.Y = r.Top; wi.Size = Math.Max(w, h);
                break;
            case ShapeElement sh: sh.X = r.Left; sh.Y = r.Top; sh.Width = w; sh.Height = h; break;
            case GridElement g when orig is GridElement og && startBounds.Height > 0:
            {
                // scale the whole grid (font, gaps, fixed widths) with the box height
                float k = h / startBounds.Height;
                g.Font.Size = Math.Max(4, (float)Math.Round(og.Font.Size * k, 1));
                g.ColumnGap = (float)Math.Round(og.ColumnGap * k, 1);
                g.RowGap = (float)Math.Round(og.RowGap * k, 1);
                if (og.ColumnWidth is float cw) g.ColumnWidth = (float)Math.Round(cw * k, 1);
                g.X = r.Left;
                g.Y = r.Top;
                break;
            }
            case TextElement t when orig is TextElement ot && startBounds.Height > 0:
                t.Font.Size = Math.Max(4, (float)Math.Round(ot.Font.Size * h / startBounds.Height, 1));
                t.Y = r.Top;
                t.X = t.Align switch
                {
                    TextAlign.Center => (r.Left + r.Right) / 2,
                    TextAlign.Right => r.Right,
                    _ => r.Left,
                };
                break;
        }
    }

    private static string Describe(Element e) => e switch
    {
        NeedleElement n => $"pivot {n.PivotX:0}, {n.PivotY:0}",
        ArcElement a => $"x {a.X:0}  y {a.Y:0}  diameter {a.Diameter:0}",
        BarElement b => $"x {b.X:0}  y {b.Y:0}  {b.Width:0} × {b.Height:0}",
        ChartElement c => $"x {c.X:0}  y {c.Y:0}  {c.Width:0} × {c.Height:0}",
        ImageElement i => $"x {i.X:0}  y {i.Y:0}" + (i.Width != null ? $"  {i.Width:0} × {i.Height:0}" : ""),
        TextElement t => $"x {t.X:0}  y {t.Y:0}  size {t.Font.Size:0.#}",
        _ => $"x {e.X:0}  y {e.Y:0}",
    };

    // ================================================================== testing

    /// <summary>Open a theme, select elements and save a screenshot of the window (development aid).</summary>
    public void Snapshot(string theme, int[] selectIndexes, string file)
    {
        RefreshThemeList(theme);
        OpenTheme(theme);
        if (_doc != null)
            SetSelection(selectIndexes.Where(i => i >= 0 && i < _doc.Theme.Elements.Count).Select(i => _doc.Theme.Elements[i]));
        Render();
        UpdateLayout();
        var root = (FrameworkElement)Content;
        var rtb = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    // ================================================================== keyboard

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox or ComboBox) return; // typing in the property panel
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.S) { Save(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Z) { _doc?.Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { _doc?.Redo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.D) { Duplicate(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.A && _doc != null) { SetSelection(_doc.Theme.Elements.Where(x => !x.Hidden && !x.Locked)); e.Handled = true; return; }
        if (ctrl && e.Key == Key.G)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) Ungroup(); else GroupSelected();
            e.Handled = true;
            return;
        }
        if (_sel.Count == 0 || _doc == null) return;
        if (e.Key == Key.Delete) { DeleteSelected(); e.Handled = true; return; }
        if (e.Key == Key.Escape) { SetSelection([]); e.Handled = true; return; }
        if (e.Key == Key.L && !ctrl) { ToggleLocked(); e.Handled = true; return; }
        float step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        (float dx, float dy) = e.Key switch
        {
            Key.Left => (-step, 0f),
            Key.Right => (step, 0f),
            Key.Up => (0f, -step),
            Key.Down => (0f, step),
            _ => (0f, 0f),
        };
        if (dx == 0 && dy == 0) return;
        var nudge = Movable;
        if (nudge.Count == 0) { _status.Text = "Locked — unlock it (🔒 or L) to move it"; e.Handled = true; return; }
        _doc.Edit(() => { foreach (var el in nudge) Offset(el, dx, dy); });
        _props.Rebuild();
        _status.Text = _sel.Count == 1 ? Describe(_sel[0]) : $"{_sel.Count} elements";
        e.Handled = true;
    }
}

/// <summary>Minimal text input dialog.</summary>
public static class Prompt
{
    public static string? Ask(Window owner, string title, string label, string initial)
    {
        var tb = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 10), MinWidth = 280 };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 80 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = label });
        panel.Children.Add(tb);
        panel.Children.Add(buttons);
        var w = new Window
        {
            Title = title,
            Owner = owner,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        ok.Click += (_, _) => w.DialogResult = true;
        tb.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true ? tb.Text.Trim() : null;
    }
}
