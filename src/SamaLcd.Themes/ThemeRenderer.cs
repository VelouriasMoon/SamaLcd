using SkiaSharp;

namespace SamaLcd.Themes;

/// <summary>
/// Draws a <see cref="Theme"/> with SkiaSharp. Keeps decoded images/GIFs cached; create one per theme
/// and reuse it for every frame. Not thread-safe.
/// </summary>
public sealed class ThemeRenderer : IDisposable
{
    private readonly Theme _theme;
    private readonly Dictionary<string, SKImage?> _images = [];
    private readonly Dictionary<string, Animation?> _anims = [];
    private readonly Dictionary<(string, bool, bool), SKTypeface> _faces = [];
    private readonly DateTime _start = DateTime.Now;

    public Theme Theme => _theme;

    /// <summary>When true, the background (color/image) is not drawn: elements over a transparent
    /// canvas, for overlaying a video that plays on the screen.</summary>
    public bool OverlayOnly { get; set; }

    /// <summary>Optional theme script; run before every frame. Owned by the caller.</summary>
    public ScriptHost? Script { get; set; }

    /// <summary>When set (editor video preview), drawn as the background instead of the background image.</summary>
    public SKImage? BackgroundFrame { get; set; }

    public ThemeRenderer(Theme theme) => _theme = theme;

    /// <summary>Earliest time the output can change (next second, or next animation frame).</summary>
    public DateTime NextChange(DateTime now)
    {
        var next = now.AddMilliseconds(1000 - now.Millisecond);
        if (Script?.NextDue is DateTime due && due < next) next = due < now ? now : due;
        foreach (var a in _theme.Elements.OfType<AnimationElement>())
        {
            if (a.Hidden) continue;
            var anim = Anim(a);
            if (anim is { Frames.Count: > 1 })
            {
                var t = now.AddMilliseconds(Math.Max(30, anim.MsUntilNextFrame(now - _start)));
                if (t < next) next = t;
            }
        }
        return next;
    }

    public void Render(SKCanvas c, int width, int height, ISensorSource sensors, DateTime now)
    {
        Script?.Tick(now, sensors);
        c.Clear(OverlayOnly ? SKColors.Transparent : Color(_theme.Background));
        c.Save();
        if (_theme.Width > 0 && _theme.Height > 0 && (_theme.Width != width || _theme.Height != height))
        {
            // fit the design into the screen, centered
            float s = Math.Min((float)width / _theme.Width, (float)height / _theme.Height);
            c.Translate((width - _theme.Width * s) / 2, (height - _theme.Height * s) / 2);
            c.Scale(s);
        }
        float w = _theme.Width > 0 ? _theme.Width : width, h = _theme.Height > 0 ? _theme.Height : height;

        if (!OverlayOnly && BackgroundFrame != null)
            c.DrawImage(BackgroundFrame, new SKRect(0, 0, w, h), Sampling);
        else if (!OverlayOnly && Image(_theme.BackgroundImage) is SKImage bg)
        {
            c.Save();
            c.ClipRect(new SKRect(0, 0, w, h));
            c.DrawImage(bg, FitRect(bg.Width, bg.Height, new SKRect(0, 0, w, h), _theme.BackgroundFit), Sampling);
            c.Restore();
        }

        foreach (var e in _theme.Elements)
        {
            if (e.Hidden) continue;
            try
            {
                switch (e)
                {
                    case TextElement t: DrawText(c, t, sensors, now); break;
                    case ImageElement i: DrawImage(c, i); break;
                    case BarElement b: DrawBar(c, b, sensors, now); break;
                    case ArcElement a: DrawArc(c, a, sensors, now); break;
                    case NeedleElement n: DrawNeedle(c, n, sensors, now); break;
                    case ChartElement ch: DrawChart(c, ch, sensors); break;
                    case AnimationElement an: DrawAnimation(c, an, now); break;
                    case ShapeElement sh: DrawShape(c, sh); break;
                    case GridElement g: DrawGrid(c, g, sensors, now); break;
                    case WeatherIconElement wi:
                        WeatherIcon.Draw(c, wi.X, wi.Y, wi.Size, (int?)sensors.Value("WEATHER_CODE"),
                            sensors.Value("WEATHER_ISDAY") != 0, wi.Color != null ? Color(wi.Color) : null);
                        break;
                }
            }
            catch
            {
                // a broken element must not take the whole screen down
            }
        }
        c.Restore();
    }

    // ------------------------------------------------------------------ elements

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private void DrawText(SKCanvas c, TextElement t, ISensorSource s, DateTime now)
    {
        string text = t.Data != null && !string.IsNullOrEmpty(t.Data.Source) && t.Data.Source != "StaticText"
            ? (t.Prefix ?? "") + DataFormat.Text(t.Data, s, now) + (t.Suffix ?? "")
            : t.Text ?? "";
        if (text.Length == 0) return;

        using var font = new SKFont(Face(t.Font), t.Font.Size) { Subpixel = true, Edging = SKFontEdging.Antialias };
        float width = Measure(font, text, t.Font.LetterSpacing);
        float x = t.Align switch
        {
            TextAlign.Center => t.X - width / 2,
            TextAlign.Right => t.X - width,
            _ => t.X,
        };
        float baseline = t.Y - font.Metrics.Ascent;
        using var paint = new SKPaint { IsAntialias = true, Color = Color(t.Font.Color) };
        if (t.Font.GradientColor is string g)
        {
            var bounds = new SKRect(x, t.Y, x + width, t.Y + font.Metrics.Descent - font.Metrics.Ascent);
            var end = t.Font.GradientDirection == 1 ? new SKPoint(bounds.Right, bounds.Top) : new SKPoint(bounds.Left, bounds.Bottom);
            paint.Shader = SKShader.CreateLinearGradient(new SKPoint(bounds.Left, bounds.Top), end,
                [Color(t.Font.Color), Color(g)], SKShaderTileMode.Clamp);
        }
        // outline first (stroke is centered on the glyph edge, so double the width), fill on top
        using var outline = t.Font.OutlineColor != null && t.Font.OutlineWidth > 0
            ? new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = t.Font.OutlineWidth * 2,
                StrokeJoin = SKStrokeJoin.Round,
                Color = Color(t.Font.OutlineColor),
            }
            : null;
        if (t.Font.LetterSpacing == 0)
        {
            if (outline != null) c.DrawText(text, x, baseline, font, outline);
            c.DrawText(text, x, baseline, font, paint);
            return;
        }
        foreach (var ch in StringInfoEnumerate(text))
        {
            if (outline != null) c.DrawText(ch, x, baseline, font, outline);
            c.DrawText(ch, x, baseline, font, paint);
            x += font.MeasureText(ch) + t.Font.LetterSpacing;
        }
    }

    private sealed record GridLayout(string[][] Cells, float[] ColX, float[] ColW, float RowH, float Width, float Height);

    private static readonly System.Text.RegularExpressions.Regex Token = new(@"\{([A-Za-z0-9_]+)(?::([^}]*))?\}");

    /// <summary>Cell texts (tokens like {CPULOAD} replaced by live values) and column positions.</summary>
    private static GridLayout LayoutGrid(GridElement g, SKFont font, ISensorSource s, DateTime now)
    {
        var cells = g.Cells().Select(row => row.Select(cell => cell.Contains('{')
            ? Token.Replace(cell, m => DataFormat.Text(new DataBinding
              {
                  Source = m.Groups[1].Value.ToUpperInvariant(),
                  Sub = m.Groups[2].Success ? m.Groups[2].Value : null,
                  ShowUnit = false,
              }, s, now))
            : cell).ToArray()).ToArray();
        int cols = cells.Length == 0 ? 0 : cells.Max(r => r.Length);
        var colW = new float[cols];
        for (int c = 0; c < cols; c++)
            colW[c] = g.ColumnWidth ?? cells.Max(r => c < r.Length ? Measure(font, StableDigits(r[c], font), g.Font.LetterSpacing) : 0);
        var colX = new float[cols];
        float x = 0;
        for (int c = 0; c < cols; c++)
        {
            colX[c] = x;
            x += colW[c] + g.ColumnGap;
        }
        float rowH = font.Metrics.Descent - font.Metrics.Ascent + g.RowGap;
        float width = cols == 0 ? 0 : x - g.ColumnGap;
        float height = cells.Length == 0 ? 0 : cells.Length * rowH - g.RowGap;
        return new GridLayout(cells, colX, colW, rowH, width, height);
    }

    /// <summary>The text with every digit replaced by the font's widest digit, so columns don't
    /// change width (and the grid doesn't jump) when numbers change.</summary>
    private static string StableDigits(string text, SKFont font)
    {
        if (!text.Any(char.IsAsciiDigit)) return text;
        char widest = '0';
        float best = 0;
        for (char d = '0'; d <= '9'; d++)
        {
            float w = font.MeasureText(d.ToString());
            if (w > best) { best = w; widest = d; }
        }
        return new string(text.Select(ch => char.IsAsciiDigit(ch) ? widest : ch).ToArray());
    }

    private void DrawGrid(SKCanvas c, GridElement g, ISensorSource s, DateTime now)
    {
        using var font = new SKFont(Face(g.Font), g.Font.Size) { Subpixel = true, Edging = SKFontEdging.Antialias };
        var l = LayoutGrid(g, font, s, now);
        using var paint = new SKPaint { IsAntialias = true };
        using var outline = g.Font.OutlineColor != null && g.Font.OutlineWidth > 0
            ? new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = g.Font.OutlineWidth * 2,
                StrokeJoin = SKStrokeJoin.Round,
                Color = Color(g.Font.OutlineColor),
            }
            : null;
        for (int r = 0; r < l.Cells.Length; r++)
        {
            float baseline = g.Y + r * l.RowH - font.Metrics.Ascent;
            for (int col = 0; col < l.Cells[r].Length; col++)
            {
                string text = l.Cells[r][col];
                var color = Color(g.CellColor(r + 1, col + 1));
                if (color.Alpha == 0) continue; // hidden row/cell
                float w = Measure(font, text, g.Font.LetterSpacing);
                float x = g.X + l.ColX[col] + g.ColumnAlign switch
                {
                    TextAlign.Center => (l.ColW[col] - w) / 2,
                    TextAlign.Right => l.ColW[col] - w,
                    _ => 0,
                };
                paint.Color = color;
                if (g.Font.LetterSpacing == 0)
                {
                    if (outline != null) c.DrawText(text, x, baseline, font, outline);
                    c.DrawText(text, x, baseline, font, paint);
                    continue;
                }
                foreach (var ch in StringInfoEnumerate(text))
                {
                    if (outline != null) c.DrawText(ch, x, baseline, font, outline);
                    c.DrawText(ch, x, baseline, font, paint);
                    x += font.MeasureText(ch) + g.Font.LetterSpacing;
                }
            }
        }
    }

    private static IEnumerable<string> StringInfoEnumerate(string s)
    {
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) yield return (string)e.Current;
    }

    private static float Measure(SKFont font, string text, float spacing)
    {
        if (spacing == 0) return font.MeasureText(text);
        var parts = StringInfoEnumerate(text).ToList();
        return parts.Sum(p => font.MeasureText(p)) + spacing * Math.Max(0, parts.Count - 1);
    }

    private void DrawImage(SKCanvas c, ImageElement i)
    {
        if (Image(i.Image) is not SKImage img) return;
        var rect = SKRect.Create(i.X, i.Y, i.Width ?? img.Width, i.Height ?? img.Height);
        if (i.Opacity >= 1)
        {
            c.DrawImage(img, rect, Sampling);
            return;
        }
        using var p = new SKPaint { Color = SKColors.White.WithAlpha((byte)(Math.Clamp(i.Opacity, 0, 1) * 255)) };
        c.DrawImage(img, rect, Sampling, p);
    }

    private void DrawBar(SKCanvas c, BarElement b, ISensorSource s, DateTime now)
    {
        double r = b.Data != null ? DataFormat.Ratio(b.Data, s, now) : 0;
        var full = SKRect.Create(b.X, b.Y, b.Width, b.Height);
        using var paint = new SKPaint { IsAntialias = true };
        if (b.TrackColor != null)
        {
            paint.Color = Color(b.TrackColor);
            c.DrawRoundRect(full, b.CornerRadius, b.CornerRadius, paint);
        }
        var fill = b.Direction switch
        {
            FillDirection.RightToLeft => new SKRect(full.Right - full.Width * (float)r, full.Top, full.Right, full.Bottom),
            FillDirection.BottomToTop => new SKRect(full.Left, full.Bottom - full.Height * (float)r, full.Right, full.Bottom),
            FillDirection.TopToBottom => new SKRect(full.Left, full.Top, full.Right, full.Top + full.Height * (float)r),
            _ => new SKRect(full.Left, full.Top, full.Left + full.Width * (float)r, full.Bottom),
        };
        paint.Color = Color(b.Color);
        if (b.GradientColor != null)
        {
            bool vertical = b.Direction is FillDirection.BottomToTop or FillDirection.TopToBottom;
            var (p0, p1) = b.GradientAcross
                ? (vertical ? (new SKPoint(full.Left, 0), new SKPoint(full.Right, 0)) : (new SKPoint(0, full.Top), new SKPoint(0, full.Bottom)))
                : b.Direction switch
            {
                FillDirection.RightToLeft => (new SKPoint(full.Right, 0), new SKPoint(full.Left, 0)),
                FillDirection.BottomToTop => (new SKPoint(0, full.Bottom), new SKPoint(0, full.Top)),
                FillDirection.TopToBottom => (new SKPoint(0, full.Top), new SKPoint(0, full.Bottom)),
                _ => (new SKPoint(full.Left, 0), new SKPoint(full.Right, 0)),
            };
            _ = vertical;
            paint.Shader = SKShader.CreateLinearGradient(p0, p1, [Color(b.Color), Color(b.GradientColor)], SKShaderTileMode.Clamp);
        }
        if (r > 0)
        {
            if (b.SegmentSize > 0)
            {
                c.Save();
                c.ClipRect(fill);
                bool vertical = b.Direction is FillDirection.BottomToTop or FillDirection.TopToBottom;
                float gap = Math.Max(1, b.SegmentSize / 3);
                float len = vertical ? full.Height : full.Width;
                for (float o = 0; o < len; o += b.SegmentSize + gap)
                {
                    var seg = vertical
                        ? SKRect.Create(full.Left, full.Top + o, full.Width, b.SegmentSize)
                        : SKRect.Create(full.Left + o, full.Top, b.SegmentSize, full.Height);
                    c.DrawRoundRect(seg, b.CornerRadius, b.CornerRadius, paint);
                }
                c.Restore();
            }
            else
            {
                c.Save();
                c.ClipRoundRect(new SKRoundRect(full, b.CornerRadius), antialias: true);
                c.DrawRect(fill, paint);
                c.Restore();
            }
        }
        if (b.BorderWidth > 0 && b.BorderColor != null)
        {
            using var bp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = b.BorderWidth, Color = Color(b.BorderColor) };
            c.DrawRoundRect(full, b.CornerRadius, b.CornerRadius, bp);
        }
    }

    private void DrawArc(SKCanvas c, ArcElement a, ISensorSource s, DateTime now)
    {
        double r = a.Data != null ? DataFormat.Ratio(a.Data, s, now) : 0;
        float half = a.Thickness / 2;
        var oval = SKRect.Create(a.X + half, a.Y + half, a.Diameter - a.Thickness, a.Diameter - a.Thickness);
        float start = a.StartAngle - 90; // Skia: 0° = 3 o'clock
        float dir = a.CounterClockwise ? -1 : 1;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = a.Thickness,
            StrokeCap = a.RoundCaps ? SKStrokeCap.Round : SKStrokeCap.Butt,
        };
        if (a.TrackColor != null)
        {
            paint.Color = Color(a.TrackColor);
            DrawArcSegments(c, oval, start, dir * a.Sweep, 0, 0, paint);
        }
        if (r <= 0) return;
        paint.Color = Color(a.Color);
        if (a.GradientColor != null)
        {
            var center = new SKPoint(oval.MidX, oval.MidY);
            // Round caps extend past the arc ends; start the gradient that much earlier so the cap
            // at the start doesn't pick up the far end of the sweep gradient.
            float capDeg = a.RoundCaps ? (float)(half / Math.Max(1, oval.Width / 2) * 180 / Math.PI) : 0;
            float span = Math.Clamp((a.Sweep + 2 * capDeg) / 360f, 0.01f, 1f);
            SKMatrix rot;
            SKColor[] colors;
            float[] pos;
            if (a.CounterClockwise)
            {
                rot = SKMatrix.CreateRotationDegrees(start + capDeg, center.X, center.Y);
                colors = [Color(a.GradientColor), Color(a.Color)];
                pos = [1 - span, 1];
            }
            else
            {
                rot = SKMatrix.CreateRotationDegrees(start - capDeg, center.X, center.Y);
                colors = [Color(a.Color), Color(a.GradientColor)];
                pos = [0, span];
            }
            paint.Shader = SKShader.CreateSweepGradient(center, colors, pos, SKShaderTileMode.Clamp, 0, 360, rot);
        }
        DrawArcSegments(c, oval, start, dir * a.Sweep * (float)r, a.SegmentAngle, a.SegmentGap ?? a.SegmentAngle / 3, paint);
    }

    private static void DrawArcSegments(SKCanvas c, SKRect oval, float start, float sweep, float segment, float gap, SKPaint paint)
    {
        if (segment <= 0)
        {
            using var path = new SKPath();
            path.AddArc(oval, start, sweep);
            c.DrawPath(path, paint);
            return;
        }
        gap = Math.Max(0.5f, gap);
        float sign = Math.Sign(sweep);
        for (float o = 0; o < Math.Abs(sweep); o += segment + gap)
        {
            using var path = new SKPath();
            path.AddArc(oval, start + sign * o, sign * Math.Min(segment, Math.Abs(sweep) - o));
            c.DrawPath(path, paint);
        }
    }

    private void DrawNeedle(SKCanvas c, NeedleElement n, ISensorSource s, DateTime now)
    {
        if (Image(n.Image) is not SKImage img) return;
        double r = n.Data != null ? DataFormat.Ratio(n.Data, s, now) : 0;
        float angle = n.AngleMin + (n.AngleMax - n.AngleMin) * (float)r;
        c.Save();
        c.Translate(n.PivotX, n.PivotY);
        c.RotateDegrees(angle);
        c.DrawImage(img, -(n.ImagePivotX ?? img.Width / 2f), -(n.ImagePivotY ?? img.Height / 2f), Sampling);
        c.Restore();
    }

    private static void DrawChart(SKCanvas c, ChartElement ch, ISensorSource s)
    {
        var rect = SKRect.Create(ch.X, ch.Y, ch.Width, ch.Height);
        if (ch.Data != null)
        {
            var hist = s.History(DataFormat.Key(ch.Data));
            int n = Math.Min(hist.Count, (int)(ch.Width / Math.Max(1, ch.Step)) + 1);
            if (n >= 2)
            {
                var (min, max) = DataFormat.Range(ch.Data, s);
                var pts = new SKPoint[n];
                for (int i = 0; i < n; i++)
                {
                    double v = hist[hist.Count - n + i];
                    float ratio = max > min ? (float)Math.Clamp((v - min) / (max - min), 0, 1) : 0;
                    float age = (n - 1 - i) * ch.Step;
                    float x = ch.Reverse ? rect.Left + age : rect.Right - age;
                    pts[i] = new SKPoint(x, rect.Bottom - ratio * rect.Height);
                }
                c.Save();
                c.ClipRect(rect);
                if (ch.FillColor != null)
                {
                    using var fillPath = new SKPath();
                    fillPath.MoveTo(pts[0].X, rect.Bottom);
                    foreach (var p in pts) fillPath.LineTo(p);
                    fillPath.LineTo(pts[^1].X, rect.Bottom);
                    fillPath.Close();
                    using var fp = new SKPaint { IsAntialias = true, Color = Color(ch.FillColor) };
                    c.DrawPath(fillPath, fp);
                }
                using var line = new SKPath();
                line.AddPoly(pts, close: false);
                using var lp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = ch.LineWidth, Color = Color(ch.LineColor), StrokeJoin = SKStrokeJoin.Round };
                c.DrawPath(line, lp);
                c.Restore();
            }
        }
        if (ch.BorderWidth > 0 && ch.BorderColor != null)
        {
            using var bp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = ch.BorderWidth, Color = Color(ch.BorderColor) };
            c.DrawRect(rect, bp);
        }
    }

    private void DrawAnimation(SKCanvas c, AnimationElement a, DateTime now)
    {
        var anim = Anim(a);
        if (anim == null || anim.Frames.Count == 0) return;
        var frame = anim.FrameAt(now - _start);
        var rect = SKRect.Create(a.X, a.Y, a.Width ?? frame.Width, a.Height ?? frame.Height);
        c.DrawImage(frame, rect, Sampling);
    }

    /// <summary>Destination rectangle for an image of the given size placed into <paramref name="box"/>.</summary>
    public static SKRect FitRect(float imgW, float imgH, SKRect box, ImageFit fit)
    {
        if (fit == ImageFit.Stretch || imgW <= 0 || imgH <= 0) return box;
        float s = fit == ImageFit.Fill ? Math.Max(box.Width / imgW, box.Height / imgH) : Math.Min(box.Width / imgW, box.Height / imgH);
        float w = imgW * s, h = imgH * s;
        return SKRect.Create(box.MidX - w / 2, box.MidY - h / 2, w, h);
    }

    /// <summary>Natural pixel size of an image/GIF element's source, if it can be loaded.</summary>
    public (float W, float H)? NaturalSize(Element e) => e switch
    {
        ImageElement i when Image(i.Image) is SKImage img => (img.Width, img.Height),
        NeedleElement n when Image(n.Image) is SKImage img => (img.Width, img.Height),
        AnimationElement a when Anim(a)?.Frames.FirstOrDefault() is SKImage f => (f.Width, f.Height),
        _ => null,
    };

    private static void DrawShape(SKCanvas c, ShapeElement s)
    {
        var r = SKRect.Create(s.X, s.Y, s.Width, s.Height);
        using var path = ShapePath(s, r);
        c.Save();
        if (s.Rotation != 0) c.RotateDegrees(s.Rotation, r.MidX, r.MidY);
        byte alpha = (byte)(Math.Clamp(s.Opacity, 0, 1) * 255);
        if (alpha < 255) c.SaveLayer(new SKPaint { Color = SKColors.White.WithAlpha(alpha) });

        if (s.FillColor != null && s.Shape != ShapeKind.Line)
        {
            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = Color(s.FillColor) };
            if (s.GradientColor != null)
            {
                SKColor[] colors = [Color(s.FillColor), Color(s.GradientColor)];
                if (s.GradientMode == GradientMode.Radial)
                {
                    fill.Shader = SKShader.CreateRadialGradient(new SKPoint(r.MidX, r.MidY), Math.Max(r.Width, r.Height) / 2, colors, SKShaderTileMode.Clamp);
                }
                else
                {
                    // gradient line through the center at the given angle, spanning the box
                    double a = s.GradientAngle * Math.PI / 180;
                    float dx = (float)Math.Cos(a), dy = (float)Math.Sin(a);
                    float half = (Math.Abs(dx) * r.Width + Math.Abs(dy) * r.Height) / 2;
                    fill.Shader = SKShader.CreateLinearGradient(
                        new SKPoint(r.MidX - dx * half, r.MidY - dy * half), new SKPoint(r.MidX + dx * half, r.MidY + dy * half),
                        colors, SKShaderTileMode.Clamp);
                }
            }
            c.DrawPath(path, fill);
        }
        if (s.StrokeColor != null && s.StrokeWidth > 0)
        {
            using var stroke = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = s.StrokeWidth,
                Color = Color(s.StrokeColor),
                StrokeCap = s.Shape == ShapeKind.Line ? SKStrokeCap.Round : SKStrokeCap.Butt,
                StrokeJoin = SKStrokeJoin.Round,
            };
            if (s.Dash > 0) stroke.PathEffect = SKPathEffect.CreateDash([s.Dash, s.Dash * 0.7f], 0);
            c.DrawPath(path, stroke);
        }
        if (alpha < 255) c.Restore();
        c.Restore();
    }

    private static SKPath ShapePath(ShapeElement s, SKRect r)
    {
        var p = new SKPath();
        switch (s.Shape)
        {
            case ShapeKind.Ellipse:
                p.AddOval(r);
                break;
            case ShapeKind.Line:
                switch (s.Direction)
                {
                    case LineDirection.DiagonalUp: p.MoveTo(r.Left, r.Bottom); p.LineTo(r.Right, r.Top); break;
                    case LineDirection.Horizontal: p.MoveTo(r.Left, r.MidY); p.LineTo(r.Right, r.MidY); break;
                    case LineDirection.Vertical: p.MoveTo(r.MidX, r.Top); p.LineTo(r.MidX, r.Bottom); break;
                    default: p.MoveTo(r.Left, r.Top); p.LineTo(r.Right, r.Bottom); break;
                }
                break;
            case ShapeKind.Triangle:
                p.MoveTo(r.MidX, r.Top);
                p.LineTo(r.Right, r.Bottom);
                p.LineTo(r.Left, r.Bottom);
                p.Close();
                break;
            case ShapeKind.Polygon:
            case ShapeKind.Star:
            {
                int n = Math.Clamp(s.Sides, 3, 64);
                bool star = s.Shape == ShapeKind.Star;
                int points = star ? n * 2 : n;
                for (int i = 0; i < points; i++)
                {
                    double a = -Math.PI / 2 + i * 2 * Math.PI / points; // first point straight up
                    float k = star && i % 2 == 1 ? Math.Clamp(s.StarDepth, 0.05f, 1f) : 1f;
                    float x = r.MidX + (float)Math.Cos(a) * r.Width / 2 * k;
                    float y = r.MidY + (float)Math.Sin(a) * r.Height / 2 * k;
                    if (i == 0) p.MoveTo(x, y); else p.LineTo(x, y);
                }
                p.Close();
                break;
            }
            default:
                if (s.CornerRadius > 0) p.AddRoundRect(r, s.CornerRadius, s.CornerRadius);
                else p.AddRect(r);
                break;
        }
        return p;
    }

    // ------------------------------------------------------------------ editor support

    /// <summary>Approximate on-canvas bounds of an element in theme coordinates (for selection/hit testing).</summary>
    public SKRect Bounds(Element e, ISensorSource sensors, DateTime now)
    {
        switch (e)
        {
            case TextElement t:
            {
                string text = t.Data != null && !string.IsNullOrEmpty(t.Data.Source) && t.Data.Source != "StaticText"
                    ? (t.Prefix ?? "") + DataFormat.Text(t.Data, sensors, now) + (t.Suffix ?? "")
                    : t.Text ?? "";
                using var font = new SKFont(Face(t.Font), t.Font.Size);
                float w = Math.Max(4, Measure(font, text.Length > 0 ? text : " ", t.Font.LetterSpacing));
                float x = t.Align switch { TextAlign.Center => t.X - w / 2, TextAlign.Right => t.X - w, _ => t.X };
                var tb = SKRect.Create(x, t.Y, w, font.Metrics.Descent - font.Metrics.Ascent);
                if (t.Font.OutlineColor != null && t.Font.OutlineWidth > 0) tb.Inflate(t.Font.OutlineWidth, t.Font.OutlineWidth);
                return tb;
            }
            case ImageElement i:
            {
                var img = Image(i.Image);
                return SKRect.Create(i.X, i.Y, i.Width ?? img?.Width ?? 50, i.Height ?? img?.Height ?? 50);
            }
            case BarElement b: return SKRect.Create(b.X, b.Y, b.Width, b.Height);
            case ArcElement a: return SKRect.Create(a.X, a.Y, a.Diameter, a.Diameter);
            case ChartElement c: return SKRect.Create(c.X, c.Y, c.Width, c.Height);
            case NeedleElement n:
            {
                var img = Image(n.Image);
                float iw = img?.Width ?? 40, ih = img?.Height ?? 40;
                float px = n.ImagePivotX ?? iw / 2, py = n.ImagePivotY ?? ih / 2;
                float r = new[] { (0f, 0f), (iw, 0f), (0f, ih), (iw, ih) }
                    .Max(p => MathF.Sqrt((p.Item1 - px) * (p.Item1 - px) + (p.Item2 - py) * (p.Item2 - py)));
                return new SKRect(n.PivotX - r, n.PivotY - r, n.PivotX + r, n.PivotY + r);
            }
            case WeatherIconElement wi: return SKRect.Create(wi.X, wi.Y, wi.Size, wi.Size);
            case ShapeElement sh: return SKRect.Create(sh.X, sh.Y, Math.Max(1, sh.Width), Math.Max(1, sh.Height));
            case GridElement g:
            {
                using var font = new SKFont(Face(g.Font), g.Font.Size);
                var l = LayoutGrid(g, font, sensors, now);
                var gb = SKRect.Create(g.X, g.Y, Math.Max(10, l.Width), Math.Max(10, l.Height));
                if (g.Font.OutlineColor != null && g.Font.OutlineWidth > 0) gb.Inflate(g.Font.OutlineWidth, g.Font.OutlineWidth);
                return gb;
            }
            case AnimationElement an:
            {
                var a = Anim(an);
                var f = a?.Frames.FirstOrDefault();
                return SKRect.Create(an.X, an.Y, an.Width ?? f?.Width ?? 50, an.Height ?? f?.Height ?? 50);
            }
        }
        return SKRect.Create(e.X, e.Y, 10, 10);
    }

    /// <summary>Forget cached images/animations (after files in the theme folder changed).</summary>
    public void ClearCache()
    {
        foreach (var i in _images.Values) i?.Dispose();
        foreach (var a in _anims.Values) a?.Dispose();
        _images.Clear();
        _anims.Clear();
    }

    // ------------------------------------------------------------------ resources

    public static SKColor Color(string? s)
    {
        if (string.IsNullOrEmpty(s)) return SKColors.Transparent;
        return SKColor.TryParse(s, out var c) ? c : SKColors.Magenta;
    }

    private SKTypeface Face(FontSpec f)
    {
        int weight = f.Weight ?? (f.Bold ? 700 : 400);
        if (f.Weight != null && f.Bold) weight = Math.Max(weight, 700);
        var key = (f.Family + "|" + weight + "|" + (f.Stretch ?? 5), f.Bold, f.Italic);
        if (_faces.TryGetValue(key, out var face)) return face;
        var style = new SKFontStyle(weight, f.Stretch ?? 5, f.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        // a font file shipped inside the theme folder wins over installed fonts
        string? file = _theme.Resolve(f.Family);
        face = (file != null && File.Exists(file) ? SKTypeface.FromFile(file) : null)
               ?? SKTypeface.FromFamilyName(f.Family, style)
               ?? SKTypeface.Default;
        return _faces[key] = face;
    }

    public SKImage? Image(string? relative)
    {
        if (string.IsNullOrEmpty(relative)) return null;
        if (_images.TryGetValue(relative, out var img)) return img;
        try
        {
            var path = _theme.Resolve(relative);
            using var bmp = path != null && File.Exists(path) ? SKBitmap.Decode(path) : null;
            img = bmp != null ? SKImage.FromBitmap(bmp) : null;
        }
        catch { img = null; }
        return _images[relative] = img;
    }

    private Animation? Anim(AnimationElement a)
    {
        if (_anims.TryGetValue(a.Source, out var anim)) return anim;
        try { anim = Animation.Load(_theme.Resolve(a.Source)!, a.Fps); }
        catch { anim = null; }
        return _anims[a.Source] = anim;
    }

    public void Dispose()
    {
        foreach (var i in _images.Values) i?.Dispose();
        foreach (var a in _anims.Values) a?.Dispose();
        foreach (var f in _faces.Values) f.Dispose();
    }
}

/// <summary>Decoded frames of a GIF/WebP animation or a folder of images.</summary>
internal sealed class Animation : IDisposable
{
    public List<SKImage> Frames { get; } = [];
    public List<int> Durations { get; } = [];
    private int _total;

    public static Animation Load(string path, float fps)
    {
        var a = new Animation();
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.GetFiles(path).Order(StringComparer.OrdinalIgnoreCase))
            {
                using var bmp = SKBitmap.Decode(f);
                if (bmp == null) continue;
                a.Frames.Add(SKImage.FromBitmap(bmp));
                a.Durations.Add((int)(1000 / Math.Max(1, fps)));
            }
        }
        else
        {
            using var codec = SKCodec.Create(path) ?? throw new InvalidDataException(path);
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            int count = Math.Max(1, codec.FrameCount);
            var frames = codec.FrameInfo;
            using var canvasBmp = new SKBitmap(info);
            for (int i = 0; i < count; i++)
            {
                var opts = new SKCodecOptions(i, i > 0 ? i - 1 : -1);
                if (i > 0 && frames[i].RequiredFrame < 0) canvasBmp.Erase(SKColors.Transparent);
                codec.GetPixels(info, canvasBmp.GetPixels(), opts);
                a.Frames.Add(SKImage.FromBitmap(canvasBmp.Copy()));
                a.Durations.Add(count > 1 ? Math.Max(20, frames[i].Duration) : 1000);
            }
        }
        a._total = Math.Max(1, a.Durations.Sum());
        return a;
    }

    private int Index(TimeSpan t)
    {
        int ms = (int)(t.TotalMilliseconds % _total);
        for (int i = 0; i < Durations.Count; i++)
        {
            if (ms < Durations[i]) return i;
            ms -= Durations[i];
        }
        return 0;
    }

    public SKImage FrameAt(TimeSpan t) => Frames[Index(t)];

    /// <summary>Milliseconds until the frame shown at <paramref name="t"/> changes.</summary>
    public int MsUntilNextFrame(TimeSpan t)
    {
        int ms = (int)(t.TotalMilliseconds % _total);
        for (int i = 0; i < Durations.Count; i++)
        {
            if (ms < Durations[i]) return Durations[i] - ms;
            ms -= Durations[i];
        }
        return 1;
    }
    public int FrameDelayMs(TimeSpan t) => Durations.Count > 0 ? Durations[Index(t)] : 1000;

    public void Dispose()
    {
        foreach (var f in Frames) f.Dispose();
    }
}
