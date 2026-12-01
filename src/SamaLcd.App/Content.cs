using SamaLcd.Themes;
using SkiaSharp;

namespace SamaLcd.App;

/// <summary>Something that draws a screen's image. Rendering happens on the device worker thread.</summary>
public interface IScreenContent : IDisposable
{
    /// <summary>Draw the full logical image.</summary>
    void Render(SKCanvas canvas, int width, int height, DateTime now);

    /// <summary>When the content next changes, or null if it is static.</summary>
    DateTime? NextChange(DateTime now);

    /// <summary>Absolute path of a video to play on the screen underneath the rendered overlay, or null.</summary>
    string? BackgroundVideo => null;

    /// <summary>The background video is already encoded for the panel (upload as-is).</summary>
    bool BackgroundVideoPanelNative => false;
}

public sealed class ClockContent : IScreenContent
{
    private readonly SKTypeface _face = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);

    public void Render(SKCanvas c, int w, int h, DateTime now)
    {
        c.Clear(new SKColor(8, 14, 28));
        float size = Math.Min(w / 4.2f, h / 2.2f);
        using var big = new SKFont(_face, size);
        using var small = new SKFont(_face, size * 0.28f);
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var dim = new SKPaint { Color = new SKColor(150, 170, 200), IsAntialias = true };
        c.DrawText(now.ToString("HH:mm:ss"), w / 2f, h / 2f + size * 0.35f, SKTextAlign.Center, big, white);
        c.DrawText(now.ToString("dddd, d MMMM"), w / 2f, h / 2f + size * 0.35f + size * 0.55f, SKTextAlign.Center, small, dim);
    }

    public DateTime? NextChange(DateTime now) => now.AddMilliseconds(1000 - now.Millisecond);

    public void Dispose() => _face.Dispose();
}

public sealed class ImageContent : IScreenContent
{
    private readonly SKImage? _image;
    private readonly string _path;

    public ImageContent(string path)
    {
        _path = path;
        try
        {
            using var bmp = SKBitmap.Decode(path);
            if (bmp != null) _image = SKImage.FromBitmap(bmp);
        }
        catch (Exception ex)
        {
            Log.Write($"image: cannot load {path}: {ex.Message}");
        }
    }

    public void Render(SKCanvas c, int w, int h, DateTime now)
    {
        c.Clear(SKColors.Black);
        if (_image == null)
        {
            using var font = new SKFont(SKTypeface.Default, Math.Max(16, w / 24f));
            using var p = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
            c.DrawText("Image not found", w / 2f, h / 2f, SKTextAlign.Center, font, p);
            c.DrawText(System.IO.Path.GetFileName(_path), w / 2f, h / 2f + font.Size * 1.4f, SKTextAlign.Center, font, p);
            return;
        }
        // cover: fill the screen, crop the overflow
        float scale = Math.Max((float)w / _image.Width, (float)h / _image.Height);
        float dw = _image.Width * scale, dh = _image.Height * scale;
        var dest = new SKRect((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2);
        c.DrawImage(_image, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }

    public DateTime? NextChange(DateTime now) => null;

    public void Dispose() => _image?.Dispose();
}

public sealed class ThemeContent : IScreenContent
{
    private ThemeRenderer? _renderer;
    private ScriptHost? _script;
    private readonly ISensorSource _sensors;
    private readonly string _folder;
    private readonly DeviceSettings? _screen;
    private DateTime _stamp;
    private long _lastCheck;

    public ThemeContent(string folder, ISensorSource sensors, DeviceSettings? screen = null)
    {
        _folder = folder;
        _sensors = sensors;
        _screen = screen;
        Load();
    }

    /// <summary>Newest change time of theme.json / script.js (edits are picked up live).</summary>
    private DateTime Stamp()
    {
        DateTime Get(string f) { var p = System.IO.Path.Combine(_folder, f); return System.IO.File.Exists(p) ? System.IO.File.GetLastWriteTimeUtc(p) : DateTime.MinValue; }
        var a = Get("theme.json");
        var b = Get(ScriptHost.FileName);
        return a > b ? a : b;
    }

    private void Load()
    {
        _script?.Dispose();
        _renderer?.Dispose();
        _script = null;
        _renderer = null;
        _stamp = Stamp();
        try
        {
            var theme = SamaLcd.Themes.Theme.Load(_folder);
            if (_screen != null) ApplyBackgroundOverride(theme, _screen);
            _renderer = new ThemeRenderer(theme);
            BackgroundVideo = theme.Resolve(theme.BackgroundVideo);
            BackgroundVideoPanelNative = theme.BackgroundVideoPanelNative;
            _renderer.OverlayOnly = BackgroundVideo != null;
            _script = ScriptHost.TryLoad(theme, m => Log.Write($"{System.IO.Path.GetFileName(_folder)}: {m}"));
            _renderer.Script = _script;
        }
        catch (Exception ex)
        {
            Log.Write($"theme: cannot load {_folder}: {ex.Message}");
        }
    }

    public void Render(SKCanvas c, int w, int h, DateTime now)
    {
        // pick up saved edits to the theme or its script (checked every 2 s, cheap)
        if (Environment.TickCount64 - _lastCheck > 2000)
        {
            _lastCheck = Environment.TickCount64;
            if (Stamp() != _stamp) Load();
        }
        if (_renderer != null)
        {
            _renderer.Render(c, w, h, _sensors, now);
            return;
        }
        c.Clear(SKColors.Black);
        using var font = new SKFont(SKTypeface.Default, Math.Max(16, w / 24f));
        using var p = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
        c.DrawText("Theme failed to load", w / 2f, h / 2f, SKTextAlign.Center, font, p);
        c.DrawText(System.IO.Path.GetFileName(_folder), w / 2f, h / 2f + font.Size * 1.4f, SKTextAlign.Center, font, p);
    }

    public DateTime? NextChange(DateTime now)
    {
        var next = _renderer?.NextChange(now);
        // without a script or animation, still look for file changes now and then
        return next ?? now.AddSeconds(2);
    }

    /// <summary>The screen's own background choice replaces the theme's (paths are absolute).</summary>
    private static void ApplyBackgroundOverride(SamaLcd.Themes.Theme t, DeviceSettings s)
    {
        if (s.BackgroundMode == BackgroundMode.Theme) return;
        // many themes draw their background as a full-screen image layer; it would cover ours
        foreach (var layer in t.FullScreenOpaqueImages().ToList()) layer.Hidden = true;
        switch (s.BackgroundMode)
        {
            case BackgroundMode.Color when s.BackgroundColor != null:
                t.Background = s.BackgroundColor;
                t.BackgroundImage = null;
                t.BackgroundVideo = null;
                break;
            case BackgroundMode.Image when s.BackgroundImage != null:
                t.BackgroundImage = s.BackgroundImage;
                t.BackgroundFit = ImageFit.Fill;
                t.BackgroundVideo = null;
                break;
            case BackgroundMode.Video when s.BackgroundVideo != null:
                t.BackgroundVideo = s.BackgroundVideo;
                t.BackgroundVideoPanelNative = false;
                break;
        }
    }

    public string? BackgroundVideo { get; private set; }
    public bool BackgroundVideoPanelNative { get; private set; }

    public void Dispose()
    {
        _script?.Dispose();
        _renderer?.Dispose();
    }
}
