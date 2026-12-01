// TurthemeExport: dump SAMA .turtheme files to neutral JSON + PNG assets.
//
// usage: TurthemeExport <theme.turtheme | folder> <outDir> [--sama "C:\...\SAMA_Multi_Eng2"]
// For each theme writes <outDir>\<themeName>\theme.raw.json and image files (img_N.png).
// Field names are SAMA's (backing-field suffixes removed); Colors are "#AARRGGBB".
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;

internal static class Program
{
    private const string DefaultSama = @"C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2";
    private static Assembly s_sama;

    private static int Main(string[] args)
    {
        var a = args.ToList();
        string sama = DefaultSama;
        s_preview = a.Remove("--preview");
        int si = a.IndexOf("--sama");
        if (si >= 0) { sama = a[si + 1]; a.RemoveRange(si, 2); }
        if (a.Count < 2)
        {
            Console.Error.WriteLine("usage: TurthemeExport <theme.turtheme|folder> <outDir> [--sama dir]");
            return 1;
        }

        s_sama = Assembly.LoadFrom(Path.Combine(sama, "SAMA.exe"));
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var n = new AssemblyName(e.Name).Name;
            if (n == "UsbMonitorL") return s_sama;
            var p = Path.Combine(sama, n + ".dll");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        var inputs = Directory.Exists(a[0])
            ? Directory.GetFiles(a[0], "*.turtheme", SearchOption.AllDirectories)
            : new[] { a[0] };
        int ok = 0;
        foreach (var file in inputs)
        {
            try
            {
                Export(file, a[1]);
                ok++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAILED {file}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.WriteLine($"exported {ok}/{inputs.Length}");
        return ok == inputs.Length ? 0 : 2;
    }

    private static void Export(string file, string outRoot)
    {
        object theme;
        using (var fs = File.OpenRead(file))
        {
#pragma warning disable SYSLIB0011
            theme = new BinaryFormatter().Deserialize(fs);
#pragma warning restore SYSLIB0011
        }
        string name = Path.GetFileNameWithoutExtension(file);
        string res = new DirectoryInfo(Path.GetDirectoryName(file)).Name; // e.g. 8001280
        string dir = Path.Combine(outRoot, res, Sanitize(name));
        Directory.CreateDirectory(dir);
        var w = new Writer(dir);
        var sb = new StringBuilder();
        sb.Append("{\"sourceFile\":").Append(Json(file))
          .Append(",\"resolutionFolder\":").Append(Json(res))
          .Append(",\"theme\":");
        w.Write(sb, theme, 0);
        sb.Append('}');
        File.WriteAllText(Path.Combine(dir, "theme.raw.json"), sb.ToString(), new UTF8Encoding(false));
        string previewNote = s_preview ? " " + Preview(theme, Path.Combine(dir, "preview.png")) : "";
        Console.WriteLine($"{res}\\{name}: {w.Images} images{previewNote}");
    }

    internal static bool s_preview;

    /// <summary>
    /// Render the theme with SAMA's own drawing code (GraphItem draw method) for comparison with
    /// SamaLcd's importer. Every data value is fixed at 50% so gauges are comparable.
    /// </summary>
    private static string Preview(object theme, string file)
    {
        var tt = theme.GetType();
        int w = (int)Prop(theme, "width"), h = (int)Prop(theme, "height");
        var list = (IEnumerable)Prop(theme, "GraphList");
        int ok = 0, failed = 0;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            if (Prop(theme, "themePic") is Image bg) g.DrawImage(bg, 0, 0, w, h);
            foreach (var item in list)
            {
                if (item == null || (bool)Prop(item, "hide")) continue;
                var md = Prop(item, "m_data");
                if (md != null)
                {
                    string dn = Prop(md, "DataName") as string;
                    if (dn != "StaticText" && dn != "TIME" && dn != "DATE" && dn != "DAY")
                    {
                        SetProp(md, "Value", "50");
                        bool showUnit = Prop(md, "ShowUnit") is bool su && su;
                        SetProp(md, "ValueWithUnit", "50" + (showUnit ? SampleUnit(dn) : ""));
                    }
                    SetProp(md, "Rate", 0.5);
                }
                var draw = item.GetType().GetMethod("昐", new[] { typeof(Graphics), typeof(bool), typeof(bool) });
                try
                {
                    draw.Invoke(item, new object[] { g, false, false });
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    File.AppendAllText(file + ".errors.txt",
                        $"{item.GetType().Name}: {(ex.InnerException ?? ex).GetType().Name}: {(ex.InnerException ?? ex).Message}\r\n");
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
        return $"(preview: {ok} drawn, {failed} failed)";
    }

    private static string SampleUnit(string dn)
    {
        switch (dn)
        {
            case "CPUTEMP": case "GPUTEMP": case "HDDTEMP": return "°";
            case "CPUCLOCK": case "GPUCLOCK": return "MHz";
            case "CPUCLOCK_G": case "GPUCLOCK_G": return "GHz";
            case "CPUPWR": case "GPUPWR": return "W";
            case "CPUVOLTAGE": case "GPUVOLTAGE": return "V";
            case "CPUFAN": case "GPUFAN": case "WATERPUMP": case "CASEFAN1": case "CASEFAN2": return "RPM";
            case "RAM": case "RAMVALID": case "RAMTOTAL": case "GPURAM": case "GPUVALIDRAM": return "MB";
            case "RAM_GB": case "RAMVALID_GB": case "RAMTOTAL_GB": return "GB";
            case "UPSPEED": case "DOWNDSPEED": return "KB/s";
            case "FPS": return "FPS";
            case "CPUMODEL": case "GPUMODEL": case "RAMMODEL": return "";
            default: return "%";
        }
    }

    private static object Prop(object o, string name)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (p != null) return p.GetValue(o);
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    ?? t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(o);
        }
        return null;
    }

    private static void SetProp(object o, string name, object value)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    ?? t.GetField("_" + name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null)
            {
                f.SetValue(o, Convert.ChangeType(value, f.FieldType, CultureInfo.InvariantCulture));
                return;
            }
        }
    }

    private static string Sanitize(string s) =>
        new string(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();

    internal static string Json(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    private sealed class Writer
    {
        private readonly string _dir;
        private readonly Dictionary<object, string> _saved = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        public int Images;

        public Writer(string dir) { _dir = dir; }

        public void Write(StringBuilder sb, object o, int depth)
        {
            if (depth > 20) { sb.Append("\"<depth>\""); return; }
            switch (o)
            {
                case null: sb.Append("null"); return;
                case string s: sb.Append(Json(s)); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case float f: sb.Append(f.ToString("R", CultureInfo.InvariantCulture)); return;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); return;
                case Enum e: sb.Append(Json(e.ToString())); return;
                case Color c: sb.Append(Json($"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}")); return;
                case Rectangle r: sb.Append($"{{\"x\":{r.X},\"y\":{r.Y},\"w\":{r.Width},\"h\":{r.Height}}}"); return;
                case Point p: sb.Append($"{{\"x\":{p.X},\"y\":{p.Y}}}"); return;
                case Image img: sb.Append(Json(SaveImage(img))); return;
            }
            var t = o.GetType();
            if (t.IsPrimitive || o is decimal)
            {
                sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture));
                return;
            }
            if (o is IEnumerable en && !(o is IDictionary))
            {
                // Queues hold live sensor history; not part of the design
                if (t.Name.StartsWith("Queue")) { sb.Append("[]"); return; }
                sb.Append('[');
                bool first = true;
                foreach (var item in en)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(sb, item, depth + 1);
                }
                sb.Append(']');
                return;
            }
            sb.Append("{\"$type\":").Append(Json(t.Name));
            for (var ct = t; ct != null && ct != typeof(object); ct = ct.BaseType)
            {
                foreach (var f in ct.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsNotSerialized) continue;
                    if (typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                    string name = f.Name;
                    if (name.StartsWith("<")) name = name.Substring(1, name.IndexOf('>') - 1);
                    name = name.TrimStart('_');
                    object v;
                    try { v = f.GetValue(o); } catch { continue; }
                    sb.Append(',').Append(Json(name)).Append(':');
                    Write(sb, v, depth + 1);
                }
            }
            sb.Append('}');
        }

        private string SaveImage(Image img)
        {
            if (_saved.TryGetValue(img, out var existing)) return existing;
            string file = $"img_{Images++}.png";
            try
            {
                img.Save(Path.Combine(_dir, file), ImageFormat.Png);
            }
            catch
            {
                using (var copy = new Bitmap(img)) copy.Save(Path.Combine(_dir, file), ImageFormat.Png);
            }
            _saved[img] = file;
            return file;
        }
    }

    private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }
}
