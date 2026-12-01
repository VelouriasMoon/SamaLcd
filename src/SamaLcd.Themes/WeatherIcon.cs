using SkiaSharp;

namespace SamaLcd.Themes;

/// <summary>Vector weather icons (WMO weather codes), so they stay sharp at any size.</summary>
public static class WeatherIcon
{
    private enum Kind { Clear, Partly, Cloudy, Fog, Drizzle, Rain, Snow, Thunder, Unknown }

    private static Kind Classify(int code) => code switch
    {
        0 or 1 => Kind.Clear,
        2 => Kind.Partly,
        3 => Kind.Cloudy,
        45 or 48 => Kind.Fog,
        51 or 53 or 55 or 56 or 57 => Kind.Drizzle,
        >= 61 and <= 67 or >= 80 and <= 82 => Kind.Rain,
        >= 71 and <= 77 or 85 or 86 => Kind.Snow,
        >= 95 => Kind.Thunder,
        _ => Kind.Unknown,
    };

    public static void Draw(SKCanvas c, float x, float y, float size, int? code, bool day, SKColor? tint)
    {
        var kind = code is int k ? Classify(k) : Kind.Unknown;
        SKColor sun = tint ?? new SKColor(255, 196, 40);
        SKColor moon = tint ?? new SKColor(230, 230, 210);
        SKColor cloud = tint ?? new SKColor(225, 230, 240);
        SKColor dark = tint ?? new SKColor(150, 160, 175);
        SKColor rain = tint ?? new SKColor(80, 170, 255);
        SKColor snow = tint ?? SKColors.White;
        SKColor bolt = tint ?? new SKColor(255, 210, 0);
        float s = size;

        c.Save();
        c.Translate(x, y);
        switch (kind)
        {
            case Kind.Clear:
                if (day) Sun(c, s * 0.5f, s * 0.5f, s * 0.22f, sun);
                else Moon(c, s * 0.5f, s * 0.5f, s * 0.3f, moon);
                break;
            case Kind.Partly:
                if (day) Sun(c, s * 0.36f, s * 0.36f, s * 0.17f, sun);
                else Moon(c, s * 0.38f, s * 0.36f, s * 0.22f, moon);
                Cloud(c, s * 0.18f, s * 0.42f, s * 0.75f, cloud);
                break;
            case Kind.Cloudy:
                Cloud(c, s * 0.02f, s * 0.22f, s * 0.6f, dark);
                Cloud(c, s * 0.15f, s * 0.36f, s * 0.82f, cloud);
                break;
            case Kind.Fog:
                using (var p = Stroke(dark, s * 0.07f))
                {
                    for (int i = 0; i < 4; i++)
                    {
                        float yy = s * (0.3f + i * 0.14f), inset = (i % 2) * s * 0.12f;
                        c.DrawLine(s * 0.12f + inset, yy, s * 0.88f - inset * 0.5f, yy, p);
                    }
                }
                break;
            case Kind.Drizzle:
            case Kind.Rain:
                Cloud(c, s * 0.08f, s * 0.12f, s * 0.84f, cloud);
                using (var p = Stroke(rain, s * (kind == Kind.Rain ? 0.06f : 0.04f)))
                {
                    int n = kind == Kind.Rain ? 3 : 4;
                    for (int i = 0; i < n; i++)
                    {
                        float xx = s * (0.3f + i * (0.45f / (n - 1)));
                        c.DrawLine(xx, s * 0.68f, xx - s * 0.07f, s * (kind == Kind.Rain ? 0.9f : 0.82f), p);
                    }
                }
                break;
            case Kind.Snow:
                Cloud(c, s * 0.08f, s * 0.12f, s * 0.84f, cloud);
                using (var p = new SKPaint { IsAntialias = true, Color = snow })
                {
                    foreach (var (xx, yy) in new[] { (0.3f, 0.75f), (0.5f, 0.85f), (0.7f, 0.75f), (0.4f, 0.93f), (0.6f, 0.95f) })
                        c.DrawCircle(s * xx, s * yy, s * 0.045f, p);
                }
                break;
            case Kind.Thunder:
                Cloud(c, s * 0.08f, s * 0.1f, s * 0.84f, dark);
                using (var path = new SKPath())
                using (var p = new SKPaint { IsAntialias = true, Color = bolt })
                {
                    path.MoveTo(s * 0.55f, s * 0.55f);
                    path.LineTo(s * 0.38f, s * 0.8f);
                    path.LineTo(s * 0.5f, s * 0.8f);
                    path.LineTo(s * 0.42f, s * 0.98f);
                    path.LineTo(s * 0.66f, s * 0.7f);
                    path.LineTo(s * 0.53f, s * 0.7f);
                    path.LineTo(s * 0.62f, s * 0.55f);
                    path.Close();
                    c.DrawPath(path, p);
                }
                break;
            default:
                using (var p = Stroke(dark, s * 0.06f))
                    c.DrawCircle(s * 0.5f, s * 0.5f, s * 0.3f, p);
                break;
        }
        c.Restore();
    }

    private static SKPaint Stroke(SKColor color, float width) =>
        new() { IsAntialias = true, Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = width, StrokeCap = SKStrokeCap.Round };

    private static void Sun(SKCanvas c, float cx, float cy, float r, SKColor color)
    {
        using var fill = new SKPaint { IsAntialias = true, Color = color };
        using var ray = Stroke(color, r * 0.28f);
        c.DrawCircle(cx, cy, r, fill);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            float cos = (float)Math.Cos(a), sin = (float)Math.Sin(a);
            c.DrawLine(cx + cos * r * 1.45f, cy + sin * r * 1.45f, cx + cos * r * 1.95f, cy + sin * r * 1.95f, ray);
        }
    }

    private static void Moon(SKCanvas c, float cx, float cy, float r, SKColor color)
    {
        using var full = new SKPath();
        full.AddCircle(cx, cy, r);
        using var bite = new SKPath();
        bite.AddCircle(cx + r * 0.55f, cy - r * 0.35f, r * 0.85f);
        using var crescent = full.Op(bite, SKPathOp.Difference);
        using var p = new SKPaint { IsAntialias = true, Color = color };
        if (crescent != null) c.DrawPath(crescent, p);
    }

    /// <summary>Cloud whose bounding box starts at (x, y) and is <paramref name="w"/> wide (about w*0.55 tall).</summary>
    private static void Cloud(SKCanvas c, float x, float y, float w, SKColor color)
    {
        using var p = new SKPaint { IsAntialias = true, Color = color };
        float h = w * 0.55f;
        c.DrawCircle(x + w * 0.3f, y + h * 0.62f, w * 0.2f, p);
        c.DrawCircle(x + w * 0.52f, y + h * 0.42f, w * 0.27f, p);
        c.DrawCircle(x + w * 0.76f, y + h * 0.66f, w * 0.18f, p);
        c.DrawRoundRect(SKRect.Create(x + w * 0.1f, y + h * 0.62f, w * 0.82f, h * 0.4f), h * 0.2f, h * 0.2f, p);
    }
}
