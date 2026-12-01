using System.Globalization;
using System.Text.Json;
using SkiaSharp;

namespace SamaLcd.Themes;

/// <summary>
/// Converts a SAMA theme dump (theme.raw.json + img_N.png written by TurthemeExport) into a SamaLcd theme.
/// Geometry rules come from SAMA's own drawing code (GraphItem/GraphArchBar/GraphStatuBar/GraphClock):
/// <list type="bullet">
/// <item>Text: GDI+ DrawString at (posX,posY), font size in points (px = pt * 4/3), alignment index
/// 0/1/2 = near/center/far around posX, GDI+ adds ~1/6 em padding on each side. With a non-zero
/// interval, characters are drawn one by one advancing MeasureString(char) + interval.</item>
/// <item>Arc: DrawArc(rect(posX,posY,diameter,diameter), start = startPer*3.6-90, sweep = totalAngel*rate),
/// pen width archWidth centered on the circle; revert fills from the far end; round = round end caps.</item>
/// <item>Bar: direction 0..3 = L→R, R→L, B→T, T→B; vertical bars swap width/height; gradient runs across.</item>
/// <item>Needle: translate(centerX,centerY), rotate(angle ± (rate-offset)*endAngle), draw image at (posX,posY).</item>
/// </list>
/// </summary>
public static class SamaImporter
{
    public sealed record Result(string Folder, string Name, List<string> Warnings);

    /// <param name="rawDir">folder with theme.raw.json and its images</param>
    /// <param name="outRoot">themes folder; the theme is written to a new subfolder</param>
    /// <param name="samaDir">SAMA install (for videos and fonts); may be null</param>
    public static Result Import(string rawDir, string outRoot, string? samaDir)
    {
        var warnings = new List<string>();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(rawDir, "theme.raw.json")));
        var root = doc.RootElement;
        var t = root.GetProperty("theme");
        string res = Str(root, "resolutionFolder") ?? "";
        string srcName = Path.GetFileNameWithoutExtension(Str(root, "sourceFile") ?? Str(t, "name") ?? "theme");

        int w = Int(t, "width"), h = Int(t, "height");
        string name = $"{srcName} ({w}x{h})";
        string dir = Path.Combine(outRoot, Safe(name));
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);

        var theme = new Theme { Name = name, Width = w, Height = h, Background = "#000000" };

        string? Copy(string? img, string newName)
        {
            if (string.IsNullOrEmpty(img)) return null;
            var src = Path.Combine(rawDir, img);
            if (!File.Exists(src)) return null;
            var dst = Path.Combine(dir, newName);
            File.Copy(src, dst, overwrite: true);
            return newName;
        }

        // ---- background
        theme.BackgroundImage = Copy(Str(t, "themePic"), "background.png");
        string? videoName = Str(t, "videoName");
        string? videoFile = FindVideo(t, videoName, res, samaDir);
        if (videoName != null)
        {
            if (videoFile != null)
            {
                File.Copy(videoFile, Path.Combine(dir, "background.mp4"), overwrite: true);
                theme.BackgroundVideo = "background.mp4";
                // SAMA's own video folder holds files already encoded for the panel
                theme.BackgroundVideoPanelNative = samaDir != null &&
                    Path.GetFullPath(videoFile).StartsWith(Path.GetFullPath(Path.Combine(samaDir, "video")), StringComparison.OrdinalIgnoreCase);
            }
            else warnings.Add($"background video '{videoName}' not found; using the background image");
        }

        // ---- elements (draw order = list order)
        int imgN = 0;
        var fonts = new FontCopier(dir, samaDir);
        foreach (var g in t.GetProperty("GraphList").EnumerateArray())
        {
            string type = Str(g, "$type") ?? "";
            bool hidden = Bool(g, "hide");
            Element? e = null;
            try
            {
                switch (type)
                {
                    case "GraphItem":
                        e = ImportText(g, fonts);
                        break;
                    case "GraphImage":
                        var img = Copy(Str(g, "bitmap"), $"image_{imgN++}.png");
                        if (img != null) e = new ImageElement { Image = img, X = Int(g, "posX"), Y = Int(g, "posY") };
                        break;
                    case "GraphClock":
                        var nimg = Copy(Str(g, "bitmap"), $"needle_{imgN++}.png");
                        if (nimg != null) e = ImportNeedle(g, nimg);
                        break;
                    case "GraphArchBar":
                        e = ImportArc(g);
                        break;
                    case "GraphStatuBar":
                        e = ImportBar(g);
                        break;
                    case "GraphLine":
                        e = ImportChart(g);
                        break;
                    case "GraphAnimation":
                        e = ImportAnimation(g, videoName, rawDir, dir, ref imgN, warnings);
                        break;
                    default:
                        warnings.Add($"unsupported element {type}");
                        break;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"{type}: {ex.Message}");
            }
            if (e == null) continue;
            e.Hidden = hidden || e.Hidden;
            // SAMA keeps a full-screen snapshot of the video as the first image; it is not drawn while
            // the video plays. An opaque image covering the whole screen would hide the video entirely.
            if (theme.BackgroundVideo != null && e is ImageElement ie && !e.Hidden && CoversScreen(Path.Combine(dir, ie.Image), ie, w, h))
            {
                e.Hidden = true;
                warnings.Add($"hid full-screen opaque image '{Str(g, "DisplayName")}' that would cover the video");
            }
            e.Name ??= ReadableName(e, Str(g, "DisplayName"));
            theme.Elements.Add(e);
        }
        warnings.AddRange(fonts.Missing.Select(f => $"font '{f}' not found; using a fallback"));
        theme.Save(dir);
        if (warnings.Count > 0) File.WriteAllLines(Path.Combine(dir, "import-warnings.txt"), warnings);
        return new Result(dir, name, warnings);
    }

    // ------------------------------------------------------------------ element mappers

    private static DataBinding? Binding(JsonElement g)
    {
        if (!g.TryGetProperty("m_data", out var md) || md.ValueKind != JsonValueKind.Object) return null;
        return new DataBinding
        {
            Source = Str(md, "DataName") ?? "",
            Sub = Str(md, "SubName"),
            ShowUnit = Bool(md, "ShowUnit"),
            Fahrenheit = Bool(g, "fahrenheit"),
        };
    }

    private static TextElement? ImportText(JsonElement g, FontCopier fonts)
    {
        var data = Binding(g);
        if (!g.TryGetProperty("fontConfig", out var fc) || fc.ValueKind != JsonValueKind.Object) return null;
        float px = Float(fc, "size") * 4f / 3f;
        int align = fc.TryGetProperty("alignment", out var al) && al.ValueKind == JsonValueKind.Object ? Int(al, "index") : 0;
        float interval = Float(fc, "interval");
        float pad = px / 6f; // GDI+ DrawString padding
        var (family, weight, stretch) = fonts.Resolve(Str(fc, "name") ?? "Microsoft YaHei");
        var font = new FontSpec
        {
            Family = family,
            Weight = weight,
            Stretch = stretch,
            Size = px,
            Bold = Bool(fc, "isBold"),
            Color = Str(fc, "color") ?? "#FFFFFFFF",
            GradientColor = Bool(g, "useGradient") ? Str(fc, "GrColor") : null,
            GradientDirection = Int(fc, "GrDirection") == 0 ? 0 : 1,
            LetterSpacing = interval != 0 ? interval + 2 * pad : 0,
        };
        float x = Int(g, "posX");
        x += align switch { 0 => pad, 2 => -pad, _ => 0 };
        var e = new TextElement
        {
            X = x,
            Y = Int(g, "posY"),
            Font = font,
            Align = align switch { 1 => TextAlign.Center, 2 => TextAlign.Right, _ => TextAlign.Left },
        };
        if (data == null || data.Source == "StaticText" || string.Equals(Str(g, "TypeName"), "Text", StringComparison.Ordinal))
        {
            e.Text = g.TryGetProperty("m_data", out var md) && md.ValueKind == JsonValueKind.Object
                ? Str(md, "ValueWithUnit") ?? Str(md, "Value") : Str(g, "DisplayName");
        }
        else e.Data = data;
        return e;
    }

    private static ArcElement ImportArc(JsonElement g)
    {
        float d = Int(g, "diameter"), thick = Int(g, "archWidth");
        float total = Int(g, "totalAngel");
        if (total == 0) total = 360;
        float start = Int(g, "startPer") * 3.6f;
        bool revert = Bool(g, "revert");
        bool block = Bool(g, "useBlock");
        return new ArcElement
        {
            X = Int(g, "posX") - thick / 2,
            Y = Int(g, "posY") - thick / 2,
            Diameter = d + thick,
            Thickness = thick,
            // reverted arcs fill from the far end back towards the start
            StartAngle = revert ? start + total : start,
            CounterClockwise = revert,
            Sweep = total,
            Color = Str(g, "FrontColor") ?? "#FFFFFFFF",
            // SAMA draws arcs with a solid pen only (useGradient is ignored for arcs)
            TrackColor = Bool(g, "trBack") ? null : Str(g, "BackColor"),
            RoundCaps = Bool(g, "round"),
            // SAMA blocks: 15° segments with 4° gaps, fill only
            SegmentAngle = block ? 15 : 0,
            SegmentGap = block ? 4 : null,
            Data = Binding(g),
        };
    }

    private static BarElement ImportBar(JsonElement g)
    {
        int dir = Int(g, "direction");
        bool vertical = dir >= 2;
        float len = Int(g, "width"), thick = Int(g, "height");
        int line = Int(g, "lineWidth");
        bool trBack = Bool(g, "trBack");
        return new BarElement
        {
            X = Int(g, "posX"),
            Y = Int(g, "posY"),
            Width = vertical ? thick : len,
            Height = vertical ? len : thick,
            Direction = (FillDirection)Math.Clamp(dir, 0, 3),
            Color = Str(g, "FrontColor") ?? "#FFFFFFFF",
            GradientColor = Bool(g, "useGradient") ? Str(g, "GradientColor") : null,
            GradientAcross = true,
            TrackColor = Bool(g, "fillBack") && !trBack ? Str(g, "BackColor") : null,
            BorderColor = line > 0 && !trBack ? Str(g, "BackColor") : null,
            BorderWidth = line > 0 && !trBack ? line : 0,
            CornerRadius = Int(g, "radius"),
            SegmentSize = Bool(g, "useSubsection") ? len / 20f * 0.75f : 0,
            Data = Binding(g),
        };
    }

    private static NeedleElement ImportNeedle(JsonElement g, string image)
    {
        float angle = Int(g, "angle"), end = Int(g, "endAngle"), offset = Float(g, "offset");
        bool revert = Bool(g, "revert");
        float a0 = revert ? angle + offset * end : angle - offset * end;
        return new NeedleElement
        {
            Image = image,
            PivotX = Int(g, "centerX"),
            PivotY = Int(g, "centerY"),
            ImagePivotX = -Int(g, "posX"),
            ImagePivotY = -Int(g, "posY"),
            AngleMin = a0,
            AngleMax = revert ? a0 - end : a0 + end,
            Data = Binding(g),
        };
    }

    private static ChartElement ImportChart(JsonElement g)
    {
        var data = Binding(g);
        float max = Float(g, "maxValue");
        if (data != null && max > 0) data.Max = max;
        return new ChartElement
        {
            X = Int(g, "posX"),
            Y = Int(g, "posY"),
            Width = Int(g, "width"),
            Height = Int(g, "height"),
            Step = Math.Max(1, Int(g, "columnWidth")),
            LineColor = Str(g, "LineColor") ?? "#FFFFFFFF",
            LineWidth = Math.Max(1, Int(g, "lineWidth")),
            FillColor = Str(g, "FillColor"),
            BorderColor = Int(g, "borderWidth") > 0 ? Str(g, "BorderColor") : null,
            BorderWidth = Int(g, "borderWidth"),
            Reverse = Bool(g, "rollDirection"),
            Data = data,
        };
    }

    private static Element? ImportAnimation(JsonElement g, string? themeVideo, string rawDir, string dir, ref int imgN, List<string> warnings)
    {
        string? file = Str(g, "FilePath");
        // SAMA keeps the theme's background video as an Animation item too; the theme video covers it
        if (themeVideo != null && file != null &&
            (file.EndsWith(themeVideo, StringComparison.OrdinalIgnoreCase) ||
             Path.GetFileNameWithoutExtension(file).Equals(Path.GetFileNameWithoutExtension(themeVideo), StringComparison.OrdinalIgnoreCase)))
            return null;
        if (file != null && File.Exists(file) && file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            string name = $"anim_{imgN++}.gif";
            File.Copy(file, Path.Combine(dir, name), overwrite: true);
            return new AnimationElement { Source = name, X = Int(g, "posX"), Y = Int(g, "posY") };
        }
        // fall back to the still frame SAMA stored
        var still = Str(g, "bitmap");
        if (still != null && File.Exists(Path.Combine(rawDir, still)))
        {
            string name = $"image_{imgN++}.png";
            File.Copy(Path.Combine(rawDir, still), Path.Combine(dir, name), overwrite: true);
            warnings.Add($"animation '{Path.GetFileName(file)}' imported as a still image");
            return new ImageElement { Image = name, X = Int(g, "posX"), Y = Int(g, "posY") };
        }
        return null;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>English layer name from what the element shows (SAMA names are mostly Chinese).</summary>
    public static string ReadableName(Element e, string? samaName)
    {
        string kind = e switch
        {
            TextElement t when t.Data != null => "Value",
            TextElement => "Text",
            ImageElement => "Image",
            BarElement => "Bar",
            ArcElement => "Arc",
            NeedleElement => "Needle",
            ChartElement => "Chart",
            AnimationElement => "GIF",
            _ => "Element",
        };
        if (e.Data is { Source.Length: > 0 } d && d.Source != "StaticText")
        {
            string label = DataSources.Find(d.Source)?.Label ?? d.Source;
            string sub = d.Sub switch
            {
                null or "" => "",
                "h:m" => " (hh:mm)",
                "h:m:s" => " (hh:mm:ss)",
                "h_12" or "h" => " (hours)",
                "m" => " (minutes)",
                "s" => " (seconds)",
                _ => $" ({d.Sub})",
            };
            return $"{kind} · {label}{sub}";
        }
        if (e is TextElement te && !string.IsNullOrWhiteSpace(te.Text))
        {
            string text = te.Text.Trim();
            return $"Text · \"{(text.Length > 24 ? text[..24] + "…" : text)}\"";
        }
        if (e is ImageElement ie)
        {
            // keep a readable original file name if SAMA recorded one ("Image_logo.png")
            string? file = samaName?.Contains('_') == true ? samaName[(samaName.IndexOf('_') + 1)..] : null;
            return string.IsNullOrWhiteSpace(file) || file.Any(c => c > 0x2E80) ? "Image" : $"Image · {file}";
        }
        return kind;
    }

    private static bool CoversScreen(string file, ImageElement e, int w, int h)
    {
        using var bmp = SKBitmap.Decode(file);
        if (bmp == null || e.X > 0 || e.Y > 0 || e.X + bmp.Width < w || e.Y + bmp.Height < h) return false;
        if (bmp.AlphaType == SKAlphaType.Opaque) return true;
        long opaque = 0, total = 0;
        for (int y = 0; y < bmp.Height; y += 4)
            for (int x = 0; x < bmp.Width; x += 4, total++)
                if (bmp.GetPixel(x, y).Alpha > 200) opaque++;
        return total > 0 && opaque > total * 0.95;
    }

    private static string? FindVideo(JsonElement t, string? videoName, string res, string? samaDir)
    {
        if (videoName == null) return null;
        var candidates = new List<string?> { Str(t, "videoPath"), Str(t, "o_videoPath") };
        if (samaDir != null)
        {
            candidates.Add(Path.Combine(samaDir, "video", res, videoName));
            var vroot = Path.Combine(samaDir, "video");
            if (Directory.Exists(vroot))
                candidates.AddRange(Directory.GetDirectories(vroot).Select(d => Path.Combine(d, videoName)));
        }
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    private static string Safe(string s) =>
        new string(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();

    private static string? Str(JsonElement e, string p) =>
        e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement e, string p) =>
        e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? (int)Math.Round(v.GetDouble()) : 0;

    private static float Float(JsonElement e, string p) =>
        e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : 0;

    private static bool Bool(JsonElement e, string p) =>
        e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Maps SAMA (GDI) font names to SkiaSharp family + weight/width, copying fonts from SAMA's fonts
    /// folder into the theme when they are not installed. GDI names weight variants as separate families
    /// ("Kumbh Sans Medium", "Bahnschrift SemiBold Condensed"); Skia uses one family with styles.
    /// </summary>
    private sealed class FontCopier(string themeDir, string? samaDir)
    {
        private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["微软雅黑"] = "Microsoft YaHei",
            ["微软雅黑 Light"] = "Microsoft YaHei Light",
            ["黑体"] = "SimHei",
            ["宋体"] = "SimSun",
            ["思源黑体 CN Bold"] = "Source Han Sans CN Bold",
        };

        private static readonly (string Word, int? Weight, int? Stretch)[] Modifiers =
        [
            ("Thin", 100, null), ("Th", 100, null), ("Hairline", 100, null),
            ("ExtraLight", 200, null), ("UltraLight", 200, null),
            ("Light", 300, null), ("Lt", 300, null), ("SemiLight", 350, null),
            ("Regular", 400, null), ("Book", 400, null), ("Normal", 400, null),
            ("Medium", 500, null), ("Md", 500, null),
            ("SemiBold", 600, null), ("DemiBold", 600, null),
            ("Bold", 700, null), ("Bd", 700, null),
            ("ExtraBold", 800, null), ("UltraBold", 800, null),
            ("Black", 900, null), ("Heavy", 900, null), ("Blk", 900, null),
            ("Condensed", null, 3), ("Cn", null, 3), ("SemiCondensed", null, 4), ("SemiConde", null, 4), ("SemiCond", null, 4),
            ("Expanded", null, 7), ("Ex", null, 7),
        ];

        private readonly Dictionary<string, (string, int?, int?)> _resolved = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string>? _samaFonts;
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);

        private static bool Installed(string family)
        {
            using var tf = SKFontManager.Default.MatchFamily(family);
            return tf != null && tf.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Split trailing style words: "Bahnschrift SemiBold Condensed" -> ("Bahnschrift", 600, 3).</summary>
        private static (string Base, int? Weight, int? Stretch) Split(string name)
        {
            var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            int? weight = null, stretch = null;
            while (words.Count > 1)
            {
                var last = words[^1];
                var m = Modifiers.FirstOrDefault(x => x.Word.Equals(last, StringComparison.OrdinalIgnoreCase));
                if (m.Word == null) break;
                weight ??= m.Weight;
                stretch ??= m.Stretch;
                words.RemoveAt(words.Count - 1);
            }
            return (string.Join(' ', words), weight, stretch);
        }

        public (string Family, int? Weight, int? Stretch) Resolve(string name)
        {
            if (_resolved.TryGetValue(name, out var r)) return r;
            string n = Aliases.TryGetValue(name, out var alias) ? alias : name;
            if (Installed(n)) return _resolved[name] = (n, null, null);

            var (baseName, weight, stretch) = Split(n);
            _samaFonts ??= ScanSamaFonts();
            // exact face from SAMA's folder ("Kumbh Sans Medium" -> KumbhSans-Medium.ttf)
            if (_samaFonts.TryGetValue(n, out var file) || _samaFonts.TryGetValue(baseName + "|" + (weight ?? 400), out file))
                return _resolved[name] = (CopyFont(file), null, null);
            if (baseName != n && Installed(baseName))
                return _resolved[name] = (baseName, weight, stretch);

            Missing.Add(name);
            return _resolved[name] = (n, weight, stretch);
        }

        private string CopyFont(string file)
        {
            Directory.CreateDirectory(Path.Combine(themeDir, "fonts"));
            string rel = Path.Combine("fonts", Path.GetFileName(file));
            File.Copy(file, Path.Combine(themeDir, rel), overwrite: true);
            return rel;
        }

        private Dictionary<string, string> ScanSamaFonts()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fdir = samaDir != null ? Path.Combine(samaDir, "fonts") : null;
            if (fdir == null || !Directory.Exists(fdir)) return map;
            foreach (var f in Directory.EnumerateFiles(fdir, "*.*", SearchOption.AllDirectories)
                         .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var tf = SKTypeface.FromFile(f);
                    if (tf == null) continue;
                    int w = tf.FontWeight;
                    map.TryAdd(tf.FamilyName + "|" + w, f);
                    var wname = Modifiers.FirstOrDefault(m => m.Weight == w && m.Word.Length > 2).Word;
                    map.TryAdd(w == 400 ? tf.FamilyName : $"{tf.FamilyName} {wname}", f);
                }
                catch { }
            }
            return map;
        }
    }
}
