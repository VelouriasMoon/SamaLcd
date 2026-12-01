using System.Diagnostics;
using SamaLcd.Core;
using SamaLcd.Themes;
using SkiaSharp;

// samalcd — test tool for the SAMA/TURZX displays (SAMA must be closed).
//   samalcd list
//   samalcd image <file> [--port COM6] [--bright 157]
//   samalcd bright <0-255> [--port COM6]
//   samalcd clock [--port COM6] [--seconds 30]

var argv = args.ToList();
string? Opt(string name)
{
    int i = argv.IndexOf(name);
    if (i < 0 || i + 1 >= argv.Count) return null;
    var v = argv[i + 1];
    argv.RemoveRange(i, 2);
    return v;
}

string? portOpt = Opt("--port");
byte bright = byte.Parse(Opt("--bright") ?? "157");
int seconds = int.Parse(Opt("--seconds") ?? "30");
bool verbose = argv.Remove("-v");

if (argv.Count == 0)
{
    Console.WriteLine("usage: samalcd list | image <file> | bright <n> | clock   [--port COMx] [--bright n] [-v]");
    return 1;
}

if (argv[0] == "script-test")
{
    // samalcd script-test <themeFolder> <outPrefix> : render 4 frames 700 ms apart with the theme's script
    var theme = Theme.Load(argv[1]);
    using var renderer = new ThemeRenderer(theme);
    using var script = ScriptHost.TryLoad(theme, Console.WriteLine);
    renderer.Script = script;
    var t0 = DateTime.Now;
    for (int i = 0; i < 4; i++)
    {
        var now = t0.AddMilliseconds(i * 700);
        using var surface = SKSurface.Create(new SKImageInfo(theme.Width, theme.Height));
        renderer.Render(surface.Canvas, theme.Width, theme.Height, new FixedSensors(), now);
        using var data = surface.Snapshot().Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes($"{argv[2]}{i}.png", data.ToArray());
        Console.WriteLine($"frame {i} at +{i * 700} ms, next due {(script?.NextDue - now)?.TotalMilliseconds:0} ms, error: {script?.LastError ?? "none"}");
    }
    return 0;
}

if (argv[0] == "fps-test")
{
    // samalcd fps-test out.txt --seconds n : log foreground FPS and top presenting processes (admin)
    using var mon = FpsMonitor.TryStart(Console.Error.WriteLine);
    using var w = new StreamWriter(argv[1]);
    if (mon == null) { w.WriteLine("could not start"); return 3; }
    for (int i = 0; i < seconds; i++)
    {
        Thread.Sleep(1000);
        var top = mon.AllFps().OrderByDescending(kv => kv.Value).Take(4)
            .Select(kv => { string n; try { n = System.Diagnostics.Process.GetProcessById(kv.Key).ProcessName; } catch { n = "?"; } return $"{n}({kv.Key})={kv.Value:0}"; });
        w.WriteLine($"{i + 1}s foreground fps={mon.ForegroundFps()?.ToString("0.0") ?? "--"}   all: {string.Join("  ", top)}");
    }
    return 0;
}

if (argv[0] == "fps-probe")
    return FpsProbe.Run(seconds, argv[1]);

if (argv[0] == "weather-icons")
{
    // samalcd weather-icons out.png : every icon, day row + night row
    int[] codes = [0, 2, 3, 45, 53, 63, 73, 95];
    using var surf = SKSurface.Create(new SKImageInfo(codes.Length * 110 + 10, 230));
    surf.Canvas.Clear(new SKColor(20, 24, 36));
    for (int i = 0; i < codes.Length; i++)
    {
        WeatherIcon.Draw(surf.Canvas, 10 + i * 110, 10, 100, codes[i], true, null);
        WeatherIcon.Draw(surf.Canvas, 10 + i * 110, 120, 100, codes[i], false, null);
    }
    using var png = surf.Snapshot().Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(argv[1], png.ToArray());
    return 0;
}

if (argv[0] == "import")
{
    // samalcd import <rawDir...> --out <themesRoot>  (rawDir = TurthemeExport output for one theme)
    string outRoot = Opt("--out") ?? ".";
    foreach (var raw in argv.Skip(1))
    {
        var r = SamaImporter.Import(raw, outRoot, @"C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2");
        Console.WriteLine($"{r.Name}: {r.Warnings.Count} warnings");
        foreach (var wn in r.Warnings) Console.WriteLine("   " + wn);
    }
    return 0;
}

if (argv[0] == "render" && argv.Remove("--fixed"))
{
    // samalcd render <themeFolder> <out.png> --fixed : every value 50, clock 12:00:00 (compare with SAMA previews)
    var theme = Theme.Load(argv[1]);
    using var renderer = new ThemeRenderer(theme);
    using var surface = SKSurface.Create(new SKImageInfo(theme.Width, theme.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
    renderer.Render(surface.Canvas, theme.Width, theme.Height, new FixedSensors(), DateTime.Today.AddHours(12));
    using var data = surface.Snapshot().Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(argv[2], data.ToArray());
    Console.WriteLine($"rendered {argv[2]}");
    return 0;
}

if (argv[0] == "render")
{
    // samalcd render <themeFolder> <out.png> [--seconds n]  (live sensors; run elevated for CPU temps)
    var theme = Theme.Load(argv[1]);
    using var hub = new SensorHub { Log = m => Console.Error.WriteLine(m) };
    hub.Start();
    Thread.Sleep(Math.Max(1, seconds) * 1000);
    if (argv.Count > 3) File.WriteAllText(argv[3], hub.Dump());
    using var renderer = new ThemeRenderer(theme);
    using var surface = SKSurface.Create(new SKImageInfo(theme.Width, theme.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
    renderer.Render(surface.Canvas, theme.Width, theme.Height, hub, DateTime.Now);
    using var data = surface.Snapshot().Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(argv[2], data.ToArray());
    Console.WriteLine($"rendered {argv[2]}");
    return 0;
}

var found = DeviceDiscovery.Find();
if (argv[0] == "list")
{
    foreach (var d in found) Console.WriteLine($"{d.Port,-6} {d.Profile.Name,-24} {d.PnpId}");
    if (found.Count == 0) Console.WriteLine("no supported displays found");
    return 0;
}

var targets = found.Where(d => portOpt == null || d.Port.Equals(portOpt, StringComparison.OrdinalIgnoreCase)).ToList();
if (targets.Count == 0) { Console.Error.WriteLine("no matching display"); return 2; }

var devices = new List<LcdDevice>();
foreach (var t in targets)
{
    var dev = new LcdDevice(t.Port, t.Profile);
    if (verbose) dev.Log = Console.WriteLine;
    dev.Open();
    Console.WriteLine($"{t.Port}: {dev.Hello()}");
    devices.Add(dev);
}

try
{
    switch (argv[0])
    {
        case "bright":
            foreach (var d in devices) d.SetBrightness(byte.Parse(argv[1]));
            break;

        case "image":
        {
            using var src = SKBitmap.Decode(argv[1]) ?? throw new FileNotFoundException(argv[1]);
            foreach (var d in devices)
            {
                var rot = d.Profile.DefaultRotation;
                var (w, h) = d.Profile.LogicalSize(rot);
                using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                surface.Canvas.Clear(SKColors.Black);
                DrawCover(surface.Canvas, src, w, h);
                var frame = FrameEncoder.ToPanel(Pixels(surface, w, h), w, h, rot);
                d.EnterImageMode(bright);
                var sw = Stopwatch.StartNew();
                d.SendFrame(frame);
                Console.WriteLine($"{d.PortName}: image sent in {sw.ElapsedMilliseconds} ms");
            }
            break;
        }

        case "clock":
        {
            using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold), 120);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            foreach (var d in devices) { d.Restart(); d.EnterImageMode(bright); }
            var end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                foreach (var d in devices)
                {
                    var rot = d.Profile.DefaultRotation;
                    var (w, h) = d.Profile.LogicalSize(rot);
                    using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                    var c = surface.Canvas;
                    c.Clear(new SKColor(10, 20, 40));
                    var text = DateTime.Now.ToString("HH:mm:ss");
                    c.DrawText(text, w / 2f, h / 2f + 40, SKTextAlign.Center, font, paint);
                    var sw = Stopwatch.StartNew();
                    var frame = FrameEncoder.ToPanel(Pixels(surface, w, h), w, h, rot);
                    long render = sw.ElapsedMilliseconds;
                    bool sent = d.SendFrame(frame);
                    Console.WriteLine($"{d.PortName}: {text} render+rotate {render} ms, send {(sent ? sw.ElapsedMilliseconds - render + " ms" : "skipped (no change)")}");
                }
                Thread.Sleep(1000 - DateTime.Now.Millisecond);
            }
            break;
        }

        default:
            Console.Error.WriteLine($"unknown command {argv[0]}");
            return 1;
    }
}
finally
{
    foreach (var d in devices) d.Close();
}
return 0;

static byte[] Pixels(SKSurface s, int w, int h)
{
    var buf = new byte[w * h * 4];
    var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
    unsafe
    {
        fixed (byte* p = buf) s.ReadPixels(info, (nint)p, w * 4, 0, 0);
    }
    return buf;
}

static void DrawCover(SKCanvas c, SKBitmap src, int w, int h)
{
    float scale = Math.Max((float)w / src.Width, (float)h / src.Height);
    float dw = src.Width * scale, dh = src.Height * scale;
    var dest = new SKRect((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2);
    using var img = SKImage.FromBitmap(src);
    c.DrawImage(img, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
}


sealed class FixedSensors : ISensorSource
{
    public double? Value(string key) => 50;
    public string? Text(string key) => key.EndsWith("MODEL") ? key : null;
    public IReadOnlyList<double> History(string key) => Enumerable.Repeat(50.0, 300).ToList();
}
