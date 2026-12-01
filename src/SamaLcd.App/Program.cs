using System.Diagnostics;
using System.IO;
using SamaLcd.Core;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace SamaLcd.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--picker-snapshot")
        {
            var app0 = new System.Windows.Application();
            Editor.ColorPicker.Snapshot(args[1], args[2]);
            return 0;
        }
        if (args.Length >= 3 && args[0] == "--editor-snapshot")
            return EditorSnapshot(args[1], args[2], args.Length > 3 ? args[3].Split(',').Select(int.Parse).ToArray() : []);

        using var mutex = new Mutex(true, "SamaLcd.SingleInstance", out bool first);
        if (!first) return 0;

        Log.Write("---- SamaLcd starting");
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        // a bug in the editor (or any UI code) must never take the screens down with it
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write($"UI error: {e.Exception}");
            e.Handled = true;
            System.Windows.MessageBox.Show(
                "Something went wrong:" + Environment.NewLine + Environment.NewLine + e.Exception.Message +
                Environment.NewLine + Environment.NewLine + "Details are in log.txt. SamaLcd keeps running.",
                "SamaLcd", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"FATAL: {e.ExceptionObject}");
        using var tray = new TrayApp(app);
        app.Run();
        return 0;
    }

    /// <summary>Development aid: render the editor window for a theme to a PNG, then exit.</summary>
    private static int EditorSnapshot(string theme, string file, int[] select)
    {
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        Services.StartSensors([]);
        // wait for real sensor values (first update includes slow disk reads), up to 40 s
        for (int i = 0; i < 80 && (Services.Sensors.Value("CPULOAD") == null || Services.Sensors.Value("GPUTEMP") == null || Services.Sensors.Value("RAM_GB") == null); i++)
            Thread.Sleep(500);
        Thread.Sleep(2500); // two more samples so charts have a little history
        var win = new Editor.EditorWindow(() => [], (_, _) => { }, _ => { }) { Left = -20000, Top = 0, ShowInTaskbar = false };
        win.Loaded += async (_, _) =>
        {
            await Task.Delay(800);
            win.Snapshot(theme, select, file);
            app.Shutdown();
        };
        win.Show();
        app.Run();
        Services.StopSensors();
        return 0;
    }
}

/// <summary>Tray icon + menu, device workers, power handling.</summary>
public sealed class TrayApp : IDisposable
{
    private readonly System.Windows.Application _app;
    private readonly AppSettings _settings;
    private readonly List<DeviceWorker> _workers = [];
    private readonly PowerWatcher _power;
    private readonly WinForms.NotifyIcon _icon;
    private readonly System.Windows.Threading.DispatcherTimer _scan;
    private readonly System.Windows.Threading.DispatcherTimer _update;

    public TrayApp(System.Windows.Application app)
    {
        _app = app;
        _settings = AppSettings.Load();
        Directory.CreateDirectory(AppSettings.ThemesFolder);
        Services.StartSensors(_settings.SensorOverrides);
        Services.StartWeather(_settings.Weather);
        Services.StartFps();
        Task.Run(VideoPrep.CleanCache);
        InstallBundledThemes();

        _icon = new WinForms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "SamaLcd",
            Visible = true,
            ContextMenuStrip = new WinForms.ContextMenuStrip(),
        };
        _icon.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        BuildMenu();

        _power = new PowerWatcher();
        _power.Suspending += OnSuspend;
        _power.Resumed += OnResume;
        _power.DisplayStateChanged += off =>
        {
            if (!_settings.OffWithMonitors && off) return;
            foreach (var w in _workers) w.SetDisplayOff(off);
        };

        if (Process.GetProcessesByName("SAMA").Length > 0)
            _icon.ShowBalloonTip(8000, "SamaLcd", "SAMA is running and holds the display ports. Close SAMA (and disable its autostart).", WinForms.ToolTipIcon.Warning);

        ScanForDevices();
        _scan = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _scan.Tick += (_, _) => ScanForDevices();
        _scan.Start();

        _update = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _update.Tick += (_, _) =>
        {
            if (!Updater.UpdateReady()) return;
            _update.Stop();
            Updater.ApplyAndRestart();
            _app.Shutdown();
        };
        _update.Start();
    }

    // ------------------------------------------------------------------ devices

    private void ScanForDevices()
    {
        IEnumerable<DeviceProfile> profiles;
        try
        {
            profiles = DeviceDiscovery.Find().Select(d => d.Profile)
                .Concat(_settings.Devices.Select(d => DeviceProfile.Known.FirstOrDefault(p => p.UsbId == d.UsbId)).OfType<DeviceProfile>())
                .Distinct();
        }
        catch (Exception ex)
        {
            Log.Write($"scan failed: {ex.Message}");
            return;
        }
        bool added = false;
        foreach (var p in profiles)
        {
            if (_workers.Any(w => w.Profile == p)) continue;
            var ds = _settings.For(p);
            var w = new DeviceWorker(p, ds, () => _settings);
            w.StatusChanged += () => _app.Dispatcher.BeginInvoke(UpdateTooltip);
            _workers.Add(w);
            added = true;
            Log.Write($"worker created for {p.Name}");
        }
        if (added) Save();
    }

    private void OnSuspend()
    {
        // Blank all screens in parallel before Windows suspends.
        Parallel.ForEach(_workers, w => w.Suspend(2500));
    }

    private void OnResume()
    {
        foreach (var w in _workers) w.Resume();
    }

    private void Save()
    {
        try { _settings.Save(); }
        catch (Exception ex) { Log.Write($"settings save failed: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ tray UI

    private void UpdateTooltip()
    {
        var text = "SamaLcd\n" + string.Join("\n", _workers.Select(w => $"{Short(w.Profile)}: {w.Status}"));
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    private static string Short(DeviceProfile p) => p == DeviceProfile.Case8 ? "Case" : p == DeviceProfile.Round21 ? "AIO" : p.Name;

    private void BuildMenu()
    {
        var m = _icon.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add(new WinForms.ToolStripMenuItem("SamaLcd") { Enabled = false });
        m.Items.Add(new WinForms.ToolStripSeparator());

        foreach (var w in _workers)
        {
            var s = w.Settings;
            var dm = new WinForms.ToolStripMenuItem($"{Short(w.Profile)}  ({w.Status})");

            var clock = new WinForms.ToolStripMenuItem("Show clock") { Checked = s.Content == ContentKind.Clock };
            clock.Click += (_, _) => { s.Content = ContentKind.Clock; Changed(w); };
            dm.DropDownItems.Add(clock);

            var img = new WinForms.ToolStripMenuItem(s.ImagePath != null ? $"Show image: {Path.GetFileName(s.ImagePath)}" : "Show image…")
            { Checked = s.Content == ContentKind.Image };
            img.Click += (_, _) => PickImage(w);
            dm.DropDownItems.Add(img);
            if (s.ImagePath != null)
            {
                var other = new WinForms.ToolStripMenuItem("Choose another image…");
                other.Click += (_, _) => PickImage(w, force: true);
                dm.DropDownItems.Add(other);
            }

            var themes = new WinForms.ToolStripMenuItem("Theme") { Checked = s.Content == ContentKind.Theme };
            var (screenW, screenH) = w.Profile.LogicalSize(s.Rotation ?? w.Profile.DefaultRotation);
            foreach (var dir in Directory.Exists(AppSettings.ThemesFolder) ? Directory.GetDirectories(AppSettings.ThemesFolder).Order() : Enumerable.Empty<string>())
            {
                if (!File.Exists(Path.Combine(dir, "theme.json"))) continue;
                // only list themes made for this screen's shape (square AIO vs wide case)
                if (ThemeSize(dir) is var (tw, th) && !SameShape(tw, th, screenW, screenH)) continue;
                string name = Path.GetFileName(dir);
                var it = new WinForms.ToolStripMenuItem(name) { Checked = s.Content == ContentKind.Theme && s.Theme == name };
                it.Click += (_, _) => { s.Theme = name; s.Content = ContentKind.Theme; Changed(w); };
                themes.DropDownItems.Add(it);
            }
            if (themes.DropDownItems.Count == 0)
                themes.DropDownItems.Add(new WinForms.ToolStripMenuItem($"(no {screenW}×{screenH} themes yet)") { Enabled = false });
            themes.DropDownItems.Add(new WinForms.ToolStripSeparator());
            var openThemes = new WinForms.ToolStripMenuItem("Open themes folder");
            openThemes.Click += (_, _) => Process.Start("explorer.exe", AppSettings.ThemesFolder);
            themes.DropDownItems.Add(openThemes);
            dm.DropDownItems.Add(themes);

            dm.DropDownItems.Add(new WinForms.ToolStripSeparator());
            var bright = new WinForms.ToolStripMenuItem("Brightness");
            foreach (var pct in new[] { 10, 25, 40, 60, 80, 100 })
            {
                byte v = (byte)Math.Round(pct * 2.55);
                var it = new WinForms.ToolStripMenuItem($"{pct}%") { Checked = Math.Abs(s.Brightness - v) < 6 };
                it.Click += (_, _) => { s.Brightness = v; Changed(w); };
                bright.DropDownItems.Add(it);
            }
            dm.DropDownItems.Add(bright);

            var rot = new WinForms.ToolStripMenuItem("Rotation");
            foreach (var r in Enum.GetValues<PanelRotation>())
            {
                var eff = s.Rotation ?? w.Profile.DefaultRotation;
                var it = new WinForms.ToolStripMenuItem(r switch
                {
                    PanelRotation.None => "0°",
                    PanelRotation.Ccw90 => "90° counter-clockwise",
                    PanelRotation.Cw90 => "90° clockwise",
                    _ => "180°",
                } + (r == w.Profile.DefaultRotation ? " (default)" : "")) { Checked = eff == r };
                it.Click += (_, _) => { s.Rotation = r == w.Profile.DefaultRotation ? null : r; Changed(w); };
                rot.DropDownItems.Add(it);
            }
            dm.DropDownItems.Add(rot);

            var bg = new WinForms.ToolStripMenuItem("Background");
            var bgTheme = new WinForms.ToolStripMenuItem("Use the theme's") { Checked = s.BackgroundMode == BackgroundMode.Theme };
            bgTheme.Click += (_, _) => { s.BackgroundMode = BackgroundMode.Theme; Changed(w); };
            var bgColor = new WinForms.ToolStripMenuItem("Color…") { Checked = s.BackgroundMode == BackgroundMode.Color };
            bgColor.Click += (_, _) =>
            {
                if (Editor.ColorPicker.Pick(null, s.BackgroundColor ?? "#000000", allowAlpha: false) is not string picked) return;
                s.BackgroundColor = picked;
                s.BackgroundMode = BackgroundMode.Color;
                Changed(w);
            };
            var bgImage = new WinForms.ToolStripMenuItem(s.BackgroundMode == BackgroundMode.Image && s.BackgroundImage != null
                ? $"Image: {Path.GetFileName(s.BackgroundImage)}" : "Image…") { Checked = s.BackgroundMode == BackgroundMode.Image };
            bgImage.Click += (_, _) =>
            {
                using var dlg = new WinForms.OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*" };
                if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;
                s.BackgroundImage = dlg.FileName;
                s.BackgroundMode = BackgroundMode.Image;
                Changed(w);
            };
            var bgVideo = new WinForms.ToolStripMenuItem(s.BackgroundMode == BackgroundMode.Video && s.BackgroundVideo != null
                ? $"Video: {Path.GetFileName(s.BackgroundVideo)}" : "Video…") { Checked = s.BackgroundMode == BackgroundMode.Video };
            bgVideo.Click += (_, _) =>
            {
                using var dlg = new WinForms.OpenFileDialog { Filter = "Videos|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.gif|All files|*.*" };
                if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;
                s.BackgroundVideo = dlg.FileName;
                s.BackgroundMode = BackgroundMode.Video;
                Changed(w);
            };
            bg.DropDownItems.AddRange([bgTheme, bgColor, bgImage, bgVideo]);
            bg.ToolTipText = "Replaces the theme's background on this screen (themes only)";
            dm.DropDownItems.Add(bg);

            bool flipOn = s.FlipVideo ?? w.Profile == DeviceProfile.Case8;
            var flip = new WinForms.ToolStripMenuItem("Flip video 180°") { Checked = flipOn };
            flip.Click += (_, _) => { s.FlipVideo = !flipOn; Changed(w); w.Reset(); };
            dm.DropDownItems.Add(flip);

            var en = new WinForms.ToolStripMenuItem("Screen on") { Checked = s.Enabled };
            en.Click += (_, _) => { s.Enabled = !s.Enabled; Changed(w); };
            dm.DropDownItems.Add(en);

            m.Items.Add(dm);
        }
        if (_workers.Count == 0)
            m.Items.Add(new WinForms.ToolStripMenuItem("No screens found") { Enabled = false });

        m.Items.Add(new WinForms.ToolStripSeparator());

        var settingsItem = new WinForms.ToolStripMenuItem("Settings…");
        settingsItem.Click += (_, _) => OpenSettings();
        m.Items.Add(settingsItem);

        var editor = new WinForms.ToolStripMenuItem("Theme editor…") { Font = new Drawing.Font(m.Font, Drawing.FontStyle.Bold) };
        editor.Click += (_, _) => OpenEditor();
        m.Items.Add(editor);

        if (ThemeImport.Available)
        {
            var imp = new WinForms.ToolStripMenuItem("Import SAMA themes");
            imp.Click += (_, _) => ImportSama(imp);
            m.Items.Add(imp);
        }

        var reset = new WinForms.ToolStripMenuItem("Reset screens");
        reset.Click += (_, _) => { foreach (var w in _workers) w.Reset(); };
        m.Items.Add(reset);

        var offMon = new WinForms.ToolStripMenuItem("Turn off with monitors") { Checked = _settings.OffWithMonitors };
        offMon.Click += (_, _) => { _settings.OffWithMonitors = !_settings.OffWithMonitors; Save(); };
        m.Items.Add(offMon);

        bool autoOn = Autostart.IsEnabled();
        var auto = new WinForms.ToolStripMenuItem("Start with Windows") { Checked = autoOn };
        auto.Click += (_, _) => { if (autoOn) Autostart.Disable(); else Autostart.Enable(); };
        m.Items.Add(auto);

        var samaTasks = Autostart.SamaTasks();
        if (samaTasks.Count > 0)
        {
            var dis = new WinForms.ToolStripMenuItem("Disable SAMA autostart");
            dis.Click += (_, _) => Autostart.DisableSamaTasks();
            m.Items.Add(dis);
        }

        var folder = new WinForms.ToolStripMenuItem("Open settings folder");
        folder.Click += (_, _) => Process.Start("explorer.exe", AppSettings.Folder);
        m.Items.Add(folder);

        m.Items.Add(new WinForms.ToolStripSeparator());
        var exit = new WinForms.ToolStripMenuItem("Exit");
        exit.Click += (_, _) => _app.Shutdown();
        m.Items.Add(exit);
    }

    /// <summary>Copy themes shipped next to the exe (themes\*) into the user's themes folder once;
    /// a theme the user already has is never overwritten.</summary>
    private static void InstallBundledThemes()
    {
        try
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "themes");
            if (!Directory.Exists(bundled)) return;
            foreach (var dir in Directory.GetDirectories(bundled))
            {
                var dest = Path.Combine(AppSettings.ThemesFolder, Path.GetFileName(dir));
                if (Directory.Exists(dest)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(dest, Path.GetRelativePath(dir, f));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(f, target);
                }
                Log.Write($"installed bundled theme {Path.GetFileName(dir)}");
            }
        }
        catch (Exception ex)
        {
            Log.Write($"bundled themes: {ex.Message}");
        }
    }

    private readonly Dictionary<string, (DateTime Stamp, int W, int H)> _themeSizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Theme design size from theme.json, cached until the file changes.</summary>
    private (int W, int H)? ThemeSize(string dir)
    {
        var file = Path.Combine(dir, "theme.json");
        try
        {
            var stamp = File.GetLastWriteTimeUtc(file);
            if (_themeSizes.TryGetValue(dir, out var c) && c.Stamp == stamp) return (c.W, c.H);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            int tw = doc.RootElement.TryGetProperty("width", out var wv) ? wv.GetInt32() : 0;
            int th = doc.RootElement.TryGetProperty("height", out var hv) ? hv.GetInt32() : 0;
            _themeSizes[dir] = (stamp, tw, th);
            return tw > 0 && th > 0 ? (tw, th) : null;
        }
        catch
        {
            return null; // unreadable: show it rather than hide it
        }
    }

    private static bool SameShape(int tw, int th, int sw, int sh) =>
        Math.Abs((double)tw / th - (double)sw / sh) < 0.05;

    private SettingsWindow? _settingsWindow;

    private void OpenSettings()
    {
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        _settingsWindow = new SettingsWindow(_settings, Save);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private Editor.EditorWindow? _editor;

    private void OpenEditor()
    {
        if (_editor != null)
        {
            _editor.Activate();
            return;
        }
        Editor.PropertyPanel.FontPoints = _settings.EditorFontPoints;
        _editor = new Editor.EditorWindow(() => _workers, (w, theme) =>
        {
            var s = w.Settings;
            s.Theme = theme;
            s.Content = ContentKind.Theme;
            Changed(w);
        }, w =>
        {
            w.Settings.Content = ContentKind.Clock;
            w.Settings.Theme = null;
            Changed(w);
        });
        _editor.FontUnitsChanged += pt => { _settings.EditorFontPoints = pt; Save(); };
        _editor.Closed += (_, _) => _editor = null;
        _editor.Show();
    }

    private bool _importing;

    private void ImportSama(WinForms.ToolStripMenuItem item)
    {
        if (_importing) return;
        _importing = true;
        _icon.ShowBalloonTip(4000, "SamaLcd", "Importing SAMA themes… this can take a minute.", WinForms.ToolTipIcon.Info);
        Task.Run(() => ThemeImport.ImportAll(msg => Log.Write("import: " + msg))).ContinueWith(t =>
        {
            _importing = false;
            string text = t.IsFaulted
                ? "Import failed: " + t.Exception?.GetBaseException().Message
                : $"Imported {t.Result.Imported} themes" + (t.Result.Failed > 0 ? $", {t.Result.Failed} failed" : "") +
                  (t.Result.Warnings > 0 ? $" ({t.Result.Warnings} warnings, see import-warnings.txt in each theme)" : "") +
                  ". Pick one under each screen's Theme menu.";
            _icon.ShowBalloonTip(8000, "SamaLcd", text, t.IsFaulted ? WinForms.ToolTipIcon.Error : WinForms.ToolTipIcon.Info);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Changed(DeviceWorker w)
    {
        Save();
        w.ApplySettings();
    }

    private void PickImage(DeviceWorker w, bool force = false)
    {
        var s = w.Settings;
        if (!force && s.ImagePath != null && File.Exists(s.ImagePath))
        {
            s.Content = ContentKind.Image;
            Changed(w);
            return;
        }
        using var dlg = new WinForms.OpenFileDialog
        {
            Title = $"Image for {Short(w.Profile)}",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif|All files|*.*",
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;
        s.ImagePath = dlg.FileName;
        s.Content = ContentKind.Image;
        Changed(w);
    }

    private static Drawing.Icon MakeIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var frame = new Drawing.SolidBrush(Drawing.Color.FromArgb(40, 50, 70));
            using var screen = new Drawing.Drawing2D.LinearGradientBrush(
                new Drawing.Rectangle(4, 4, 24, 24), Drawing.Color.FromArgb(0, 200, 255), Drawing.Color.FromArgb(160, 60, 255), 45f);
            g.FillEllipse(frame, 1, 1, 30, 30);
            g.FillEllipse(screen, 5, 5, 22, 22);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _scan.Stop();
        _update.Stop();
        _power.Dispose();
        foreach (var w in _workers) w.Dispose();
        Services.StopSensors();
        _icon.Visible = false;
        _icon.Dispose();
        Log.Write("---- SamaLcd stopped");
    }
}
