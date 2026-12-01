using System.Text.Json;
using System.Text.Json.Serialization;

namespace SamaLcd.Themes;

/// <summary>
/// A SamaLcd theme: a folder containing theme.json plus its assets (images, videos).
/// Coordinates are in logical pixels of the theme's Width x Height.
/// </summary>
public sealed class Theme
{
    public int Version { get; set; } = 1;
    public string Name { get; set; } = "Untitled";
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Background fill color (#RRGGBB or #AARRGGBB).</summary>
    public string Background { get; set; } = "#000000";
    /// <summary>Background image file, relative to the theme folder. Drawn to fill the screen.</summary>
    public string? BackgroundImage { get; set; }
    /// <summary>Background video file (relative). Uploaded to the screen and played there; elements are overlaid.</summary>
    public string? BackgroundVideo { get; set; }
    /// <summary>The video is already encoded for the screen in panel orientation (e.g. taken from SAMA);
    /// upload it as-is instead of converting.</summary>
    public bool BackgroundVideoPanelNative { get; set; }
    /// <summary>How the background image is scaled to the screen.</summary>
    public ImageFit BackgroundFit { get; set; } = ImageFit.Stretch;

    public List<Element> Elements { get; set; } = [];

    [JsonIgnore] public string Folder { get; set; } = "";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static Theme Load(string pathOrFolder)
    {
        string file = Directory.Exists(pathOrFolder) ? Path.Combine(pathOrFolder, "theme.json") : pathOrFolder;
        var t = JsonSerializer.Deserialize<Theme>(File.ReadAllText(file), Json)
                ?? throw new InvalidDataException($"empty theme: {file}");
        t.Folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        return t;
    }

    public void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "theme.json"), JsonSerializer.Serialize(this, Json));
        Folder = folder;
    }

    /// <summary>
    /// Image layers that act as the theme's own background: (nearly) opaque and covering the whole screen.
    /// They hide a background video or a per-screen background, so callers may hide them.
    /// </summary>
    public IEnumerable<ImageElement> FullScreenOpaqueImages()
    {
        foreach (var e in Elements.OfType<ImageElement>())
        {
            if (e.Hidden || Resolve(e.Image) is not string file || !File.Exists(file)) continue;
            using var bmp = SkiaSharp.SKBitmap.Decode(file);
            if (bmp == null) continue;
            float w = e.Width ?? bmp.Width, h = e.Height ?? bmp.Height;
            if (e.X > 0 || e.Y > 0 || e.X + w < Width || e.Y + h < Height) continue;
            if (bmp.AlphaType == SkiaSharp.SKAlphaType.Opaque) { yield return e; continue; }
            long opaque = 0, total = 0;
            for (int y = 0; y < bmp.Height; y += 4)
                for (int x = 0; x < bmp.Width; x += 4, total++)
                    if (bmp.GetPixel(x, y).Alpha > 200) opaque++;
            if (total > 0 && opaque > total * 0.95) yield return e;
        }
    }

    public string? Resolve(string? relative) =>
        string.IsNullOrEmpty(relative) ? null : Path.IsPathRooted(relative) ? relative : Path.Combine(Folder, relative);
}

public enum TextAlign { Left, Center, Right }

/// <summary>Stretch = exact size (may distort), Fill = cover keeping aspect (crops), Fit = contain keeping aspect.</summary>
public enum ImageFit { Stretch, Fill, Fit }

/// <summary>0 = fills left→right, 1 = right→left, 2 = bottom→top, 3 = top→bottom.</summary>
public enum FillDirection { LeftToRight, RightToLeft, BottomToTop, TopToBottom }

public sealed class FontSpec
{
    public string Family { get; set; } = "Segoe UI";
    /// <summary>Size in pixels.</summary>
    public float Size { get; set; } = 24;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    /// <summary>Explicit weight 100-900 (overrides Bold), e.g. 500 = Medium.</summary>
    public int? Weight { get; set; }
    /// <summary>Explicit width 1-9 (5 = normal, 3 = condensed, 4 = semi-condensed).</summary>
    public int? Stretch { get; set; }
    public string Color { get; set; } = "#FFFFFF";
    /// <summary>Optional second color for a vertical/horizontal gradient.</summary>
    public string? GradientColor { get; set; }
    /// <summary>0 = vertical (top→bottom), 1 = horizontal (left→right).</summary>
    public int GradientDirection { get; set; }
    /// <summary>Extra spacing between characters, in pixels.</summary>
    public float LetterSpacing { get; set; }
    /// <summary>Outline around the letters (drawn behind the text); null = none.</summary>
    public string? OutlineColor { get; set; }
    /// <summary>Outline thickness in pixels, measured outward from the letter edge.</summary>
    public float OutlineWidth { get; set; } = 2;
}

/// <summary>Reference to a live value: a sensor or clock source plus optional sub-selector.</summary>
public sealed class DataBinding
{
    /// <summary>SAMA-compatible data name, e.g. CPUTEMP, GPULOAD, TIME, DATE, DRVLOAD.</summary>
    public string Source { get; set; } = "";
    /// <summary>Sub selector: time/date format ("h:m"), drive letter ("C"), disk index ("1").</summary>
    public string? Sub { get; set; }
    public bool ShowUnit { get; set; } = true;
    public bool Fahrenheit { get; set; }
    /// <summary>Range used by bars, arcs, needles and charts. Defaults depend on the source.</summary>
    public double? Min { get; set; }
    public double? Max { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextElement), "text")]
[JsonDerivedType(typeof(ImageElement), "image")]
[JsonDerivedType(typeof(BarElement), "bar")]
[JsonDerivedType(typeof(ArcElement), "arc")]
[JsonDerivedType(typeof(NeedleElement), "needle")]
[JsonDerivedType(typeof(ChartElement), "chart")]
[JsonDerivedType(typeof(AnimationElement), "animation")]
[JsonDerivedType(typeof(WeatherIconElement), "weatherIcon")]
[JsonDerivedType(typeof(ShapeElement), "shape")]
[JsonDerivedType(typeof(GridElement), "grid")]
public abstract class Element
{
    public string? Name { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public bool Hidden { get; set; }
    /// <summary>Editor folder this element belongs to (null = none). Members are kept next to each other in the layer order.</summary>
    public string? Group { get; set; }
    /// <summary>Editor only: can't be clicked or moved on the canvas.</summary>
    public bool Locked { get; set; }
    public DataBinding? Data { get; set; }
}

/// <summary>Static text (<see cref="Text"/>) or a live value (<see cref="Element.Data"/>).
/// X/Y is the anchor: top-left, top-center or top-right depending on <see cref="Align"/>.</summary>
public sealed class TextElement : Element
{
    public string? Text { get; set; }
    public FontSpec Font { get; set; } = new();
    public TextAlign Align { get; set; }
    /// <summary>Optional prefix/suffix around a live value.</summary>
    public string? Prefix { get; set; }
    public string? Suffix { get; set; }
}

public sealed class ImageElement : Element
{
    public string Image { get; set; } = "";
    /// <summary>Draw size; null = natural size.</summary>
    public float? Width { get; set; }
    public float? Height { get; set; }
    public float Opacity { get; set; } = 1;
}

public sealed class BarElement : Element
{
    public float Width { get; set; } = 200;
    public float Height { get; set; } = 12;
    public FillDirection Direction { get; set; }
    public string Color { get; set; } = "#00C8FF";
    public string? GradientColor { get; set; }
    /// <summary>Gradient runs across the bar (perpendicular to the fill direction) instead of along it.</summary>
    public bool GradientAcross { get; set; }
    /// <summary>Track color; null = no track.</summary>
    public string? TrackColor { get; set; }
    public float CornerRadius { get; set; }
    public float BorderWidth { get; set; }
    public string? BorderColor { get; set; }
    /// <summary>Draw as discrete blocks of this size (0 = continuous).</summary>
    public float SegmentSize { get; set; }
}

public sealed class ArcElement : Element
{
    /// <summary>X/Y is the top-left of the arc's bounding square.</summary>
    public float Diameter { get; set; } = 100;
    public float Thickness { get; set; } = 10;
    /// <summary>Degrees, 0 = 12 o'clock, clockwise.</summary>
    public float StartAngle { get; set; }
    public float Sweep { get; set; } = 360;
    public bool CounterClockwise { get; set; }
    public string Color { get; set; } = "#00C8FF";
    public string? GradientColor { get; set; }
    /// <summary>Track color; null = no track.</summary>
    public string? TrackColor { get; set; }
    public bool RoundCaps { get; set; }
    /// <summary>Segment angle in degrees for a blocky fill (0 = continuous). The track stays continuous.</summary>
    public float SegmentAngle { get; set; }
    /// <summary>Gap between segments in degrees (default: a third of the segment).</summary>
    public float? SegmentGap { get; set; }
}

/// <summary>An image rotated around a pivot according to the value (analog gauges, clock hands).</summary>
public sealed class NeedleElement : Element
{
    public string Image { get; set; } = "";
    /// <summary>Pivot on screen.</summary>
    public float PivotX { get; set; }
    public float PivotY { get; set; }
    /// <summary>Pivot inside the image (pixels from its top-left). Null = image center.</summary>
    public float? ImagePivotX { get; set; }
    public float? ImagePivotY { get; set; }
    /// <summary>Angles in degrees (0 = image as drawn) for the minimum and maximum value.</summary>
    public float AngleMin { get; set; }
    public float AngleMax { get; set; } = 360;
}

public sealed class ChartElement : Element
{
    public float Width { get; set; } = 200;
    public float Height { get; set; } = 60;
    /// <summary>Horizontal distance between samples in pixels.</summary>
    public float Step { get; set; } = 4;
    public string LineColor { get; set; } = "#00C8FF";
    public float LineWidth { get; set; } = 1.5f;
    public string? FillColor { get; set; }
    public string? BorderColor { get; set; }
    public float BorderWidth { get; set; }
    /// <summary>Draw newest sample on the left instead of the right.</summary>
    public bool Reverse { get; set; }
}

public enum ShapeKind { Rectangle, Ellipse, Line, Triangle, Polygon, Star }
/// <summary>How a line crosses its box.</summary>
public enum LineDirection { Diagonal, DiagonalUp, Horizontal, Vertical }
public enum GradientMode { Linear, Radial }

/// <summary>Vector shape: panels, frames, dividers, accents. X/Y/Width/Height is the bounding box
/// (for a line: from top-left to bottom-right corner).</summary>
public sealed class ShapeElement : Element
{
    public ShapeKind Shape { get; set; } = ShapeKind.Rectangle;
    public float Width { get; set; } = 200;
    public float Height { get; set; } = 120;
    /// <summary>For lines: corner to corner (down or up), or straight across / down the middle of the box.</summary>
    public LineDirection Direction { get; set; }
    /// <summary>Rounded corners for rectangles.</summary>
    public float CornerRadius { get; set; }
    /// <summary>Number of sides (polygon) or points (star).</summary>
    public int Sides { get; set; } = 6;
    /// <summary>Inner radius of a star as a fraction of the outer radius.</summary>
    public float StarDepth { get; set; } = 0.5f;

    /// <summary>Fill color; null = no fill.</summary>
    public string? FillColor { get; set; }
    /// <summary>Second color for a gradient fill; null = solid.</summary>
    public string? GradientColor { get; set; }
    public GradientMode GradientMode { get; set; }
    /// <summary>Direction of a linear gradient in degrees (0 = left→right, 90 = top→bottom).</summary>
    public float GradientAngle { get; set; } = 90;

    /// <summary>Outline color; null = no outline.</summary>
    public string? StrokeColor { get; set; }
    public float StrokeWidth { get; set; } = 2;
    /// <summary>Dash length for a dashed outline (0 = solid).</summary>
    public float Dash { get; set; }

    /// <summary>Rotation in degrees around the shape's center.</summary>
    public float Rotation { get; set; }
    public float Opacity { get; set; } = 1;
}

/// <summary>Icon for the current weather (sun/moon, clouds, rain, snow, thunder, fog), drawn as vector art.</summary>
public sealed class WeatherIconElement : Element
{
    public float Size { get; set; } = 96;
    /// <summary>Single color for the whole icon; null = natural colors (yellow sun, grey clouds, blue rain).</summary>
    public string? Color { get; set; }
}

/// <summary>An animated GIF (or image sequence folder) drawn in a rectangle.</summary>
public sealed class AnimationElement : Element
{
    public string Source { get; set; } = "";
    public float? Width { get; set; }
    public float? Height { get; set; }
    /// <summary>Frames per second when Source is a folder of images.</summary>
    public float Fps { get; set; } = 10;
}
