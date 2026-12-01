using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace SamaLcd.Themes;

/// <summary>
/// Runs a theme's script.js (JavaScript, via Jint) to animate the theme at runtime.
///
/// Sandbox: the script only sees the functions below and the theme's elements. No file system, network,
/// .NET types or other programs; each call is limited in time and memory, so a broken script is stopped
/// and logged instead of freezing the screens. The script changes the in-memory theme only, never theme.json.
///
/// Script API:
///   el(name)            element by its layer name (properties as in the editor: text, x, y, hidden,
///                       opacity, fillColor, strokeColor, color, font.color, font.size, rotation, ...)
///   group(name)         the elements in an editor group (an array; empty if none)
///   reset(target, prop) put an element back as designed (target: element, layer name or group(...);
///                       prop optional, e.g. "fillColor" or "font.color")
///   resetAll()          put every element back as designed
///   every(ms, fn)       call fn repeatedly (minimum 33 ms)
///   after(ms, fn)       call fn once
///   sensor(key)         number or null ("CPUTEMP", "GPULOAD", "WEATHER_TEMP", ...)
///   sensorText(key)     formatted text, e.g. "54°"
///   log(message)        write to SamaLcd's log
///   new Date(), Math.*  standard JavaScript
///   Text grids also have setCell/getCell/setRowColor/setCellColor/clearColors/scramble (see GridElement).
/// </summary>
public sealed class ScriptHost : IDisposable
{
    public const string FileName = "script.js";

    private sealed class ScriptTimer
    {
        public required JsValue Fn;
        public double Interval;
        public bool Repeat;
        public DateTime Next;
    }

    private readonly Engine _engine;
    private readonly Theme _theme;
    private readonly List<ScriptTimer> _timers = [];
    private ISensorSource? _sensors;
    private DateTime _now = DateTime.Now;
    private DateTime _lastErrorLog = DateTime.MinValue;

    public string? LastError { get; private set; }
    public Action<string>? Log { get; set; }

    private ScriptHost(Theme theme, string code, Action<string>? log)
    {
        _theme = theme;
        Log = log;
        _engine = new Engine(o =>
        {
            o.TimeoutInterval(TimeSpan.FromMilliseconds(250));
            o.LimitMemory(32_000_000);
            o.LimitRecursion(200);
            o.MaxStatements(2_000_000);
            o.Strict();
            // el("x").fillColor and el("x").FillColor both work
            o.SetTypeResolver(new TypeResolver { MemberNameComparer = StringComparer.OrdinalIgnoreCase });
        });
        _engine.SetValue("el", new Func<string, object?>(Find));
        _engine.SetValue("group", new Func<string, Element[]>(name =>
            _theme.Elements.Where(e => string.Equals(e.Group, name, StringComparison.OrdinalIgnoreCase)).ToArray()));
        _engine.SetValue("every", new Action<double, JsValue>((ms, fn) => AddTimer(ms, fn, true)));
        _engine.SetValue("after", new Action<double, JsValue>((ms, fn) => AddTimer(ms, fn, false)));
        _engine.SetValue("sensor", new Func<string, double?>(k => _sensors?.Value(k)));
        _engine.SetValue("sensorText", new Func<string, string?>(k => _sensors == null ? null :
            DataFormat.Text(new DataBinding { Source = k.Split(':')[0], Sub = k.Contains(':') ? k[(k.IndexOf(':') + 1)..] : null }, _sensors, _now)));
        _engine.SetValue("log", new Action<object?>(m => Log?.Invoke($"script: {m}")));
        // remember every element as designed, for reset()
        foreach (var e in theme.Elements)
            _original[e] = System.Text.Json.JsonSerializer.Serialize(e, Theme.Json);
        _engine.SetValue("reset", new Action<JsValue, JsValue>((target, prop) =>
        {
            string? path = prop is not null && prop.IsString() ? prop.AsString() : null;
            if (target is null) return;
            foreach (var e in Targets(target)) Reset(e, path);
        }));
        _engine.SetValue("resetAll", new Action(() => { foreach (var e in _theme.Elements) Reset(e, null); }));
        Run(() => _engine.Execute(code, FileName));
    }

    private readonly Dictionary<Element, string> _original = new(ReferenceEqualityComparer.Instance);

    /// <summary>Elements meant by a reset() argument: an element, a layer name, or a list such as group("Top").</summary>
    private IEnumerable<Element> Targets(JsValue v)
    {
        if (v.IsString()) return Find(v.AsString()) is Element found ? [found] : [];
        if (v is ObjectWrapper w)
            return w.Target switch
            {
                Element e => [e],
                IEnumerable<Element> list => list.ToList(),
                _ => [],
            };
        if (v is Jint.Native.JsArray arr) return arr.SelectMany(Targets).ToList();
        return [];
    }

    /// <summary>Put an element (or one property, e.g. "fillColor" or "font.color") back as designed in the editor.</summary>
    private void Reset(Element e, string? path)
    {
        if (!_original.TryGetValue(e, out var json)) return; // not part of the theme as loaded
        object original = System.Text.Json.JsonSerializer.Deserialize<Element>(json, Theme.Json)!;
        object current = e;
        if (path == null)
        {
            CopyAll(original, current);
            if (e is GridElement g) g.ClearColors();
            return;
        }
        var parts = path.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            var p = current.GetType().GetProperty(parts[i],
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase)
                ?? throw new JavaScriptException(_engine.Intrinsics.Error, $"reset: \"{e.Name}\" has no property \"{parts[i]}\"");
            if (i == parts.Length - 1)
            {
                if (!p.CanWrite) throw new JavaScriptException(_engine.Intrinsics.Error, $"reset: \"{parts[i]}\" can't be reset");
                p.SetValue(current, p.GetValue(original));
                return;
            }
            original = p.GetValue(original)!;
            current = p.GetValue(current)!;
        }
    }

    private static void CopyAll(object from, object to)
    {
        foreach (var p in to.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!p.CanWrite || !p.CanRead || p.GetIndexParameters().Length > 0) continue;
            if (p.PropertyType == typeof(FontSpec) && p.GetValue(to) is FontSpec f)
                CopyAll(p.GetValue(from)!, f); // keep the same font object, so saved references stay valid
            else
                p.SetValue(to, p.GetValue(from));
        }
    }

    /// <summary>Load script.js from the theme folder, or null if there is none.</summary>
    public static ScriptHost? TryLoad(Theme theme, Action<string>? log)
    {
        var file = theme.Resolve(FileName);
        if (file == null || !File.Exists(file)) return null;
        try { return new ScriptHost(theme, File.ReadAllText(file), log); }
        catch (Exception ex)
        {
            log?.Invoke($"script: cannot load: {ex.Message}");
            return null;
        }
    }

    private Element? Find(string name) =>
        _theme.Elements.FirstOrDefault(e => e.Name == name)
        ?? _theme.Elements.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    private void AddTimer(double ms, JsValue fn, bool repeat)
    {
        if (fn is not Jint.Native.Function.Function) throw new JavaScriptException("every/after need a function");
        ms = Math.Max(33, ms);
        _timers.Add(new ScriptTimer { Fn = fn, Interval = ms, Repeat = repeat, Next = _now.AddMilliseconds(ms) });
    }

    /// <summary>Run due timers. Call before each render.</summary>
    public void Tick(DateTime now, ISensorSource sensors)
    {
        _now = now;
        _sensors = sensors;
        foreach (var t in _timers.ToList())
        {
            if (t.Next > now) continue;
            Run(() => _engine.Invoke(t.Fn));
            if (!t.Repeat) { _timers.Remove(t); continue; }
            t.Next = t.Next.AddMilliseconds(t.Interval);
            if (t.Next <= now) t.Next = now.AddMilliseconds(t.Interval); // fell behind: don't burst
        }
    }

    /// <summary>When the next timer fires (renderers schedule a frame for it).</summary>
    public DateTime? NextDue => _timers.Count == 0 ? null : _timers.Min(t => t.Next);

    private void Run(Action a)
    {
        try
        {
            a();
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                JavaScriptException js => $"line {js.Location.Start.Line}: {js.Message}",
                TimeoutException => "script took too long (stopped after 250 ms)",
                MemoryLimitExceededException => "script used too much memory",
                StatementsCountOverflowException => "script ran too many statements (endless loop?)",
                _ => ex.Message,
            };
            // log at most once a minute so a failing timer can't flood the log
            if (DateTime.Now - _lastErrorLog > TimeSpan.FromMinutes(1))
            {
                _lastErrorLog = DateTime.Now;
                Log?.Invoke($"script error: {LastError}");
            }
        }
    }

    public void Dispose() => _engine.Dispose();

    /// <summary>Starter script written by the editor's "Edit script" button.</summary>
    public const string Template = """
        // SamaLcd theme script
        // ---------------------------------------------------------------------------
        // Runs while the theme is shown and changes elements on the fly.
        // Elements are found by their layer name in the editor:  el("Layer name")
        // Saving this file updates the editor and the screens within a couple of seconds.
        //
        // Useful properties (same as the editor's properties panel):
        //   text  x  y  hidden  opacity  rotation            (most elements)
        //   fillColor  strokeColor                          (shapes)
        //   color                                           (bars, arcs)
        //   font.color  font.size  font.outlineColor        (text)
        // Colors are "#RRGGBB" or "#AARRGGBB".
        //
        // Functions:
        //   group("Top")          all elements in an editor group, e.g.
        //                         for (const e of group("Top")) e.hidden = true;
        //   reset(el("X"))        put a layer back the way it is in the editor
        //   reset(el("X"), "fillColor")   ...just one property ("font.color" works too)
        //   reset(group("Top"))   a whole group;   resetAll()  everything
        //   every(ms, function)   run repeatedly, e.g. every(2000, ...) = every 2 seconds
        //   after(ms, function)   run once after a delay
        //   sensor("CPUTEMP")     a sensor value (number), e.g. GPULOAD, RAMLOAD, WEATHER_TEMP
        //   log("message")        write to SamaLcd's log.txt
        //
        // The examples below only do something if a layer with that name exists,
        // so rename them to match your own layers.
        // ---------------------------------------------------------------------------

        // 1) Blink: switch a shape between two colors every 2 seconds
        let bright = true;
        every(2000, () => {
          const light = el("Status light");
          if (!light) return;
          bright = !bright;
          light.fillColor = bright ? "#FF9900" : "#663D00";
        });

        // 2) Show / hide: toggle an element every 3 seconds
        every(3000, () => {
          const warning = el("Warning text");
          if (warning) warning.hidden = !warning.hidden;
        });

        // 3) Stardate from the current date (TNG style: 1000 units per year)
        //    Change baseYear/baseStardate to taste; 2364 = stardate 41000 in the show.
        const baseYear = 2026, baseStardate = 41000;
        every(1000, () => {
          const label = el("Stardate");
          if (!label) return;
          const now = new Date();
          const start = new Date(now.getFullYear(), 0, 1);
          const end = new Date(now.getFullYear() + 1, 0, 1);
          const yearFraction = (now - start) / (end - start);
          const stardate = baseStardate + (now.getFullYear() - baseYear) * 1000 + yearFraction * 1000;
          label.text = "STARDATE " + stardate.toFixed(1);
        });

        // 4) Move: slide a bar back and forth, one step every 50 ms
        let offset = 0, direction = 1;
        every(50, () => {
          const bar = el("Scanner bar");
          if (!bar) return;
          offset += 4 * direction;
          if (offset > 200 || offset < 0) direction = -direction;
          bar.x = 100 + offset;
        });

        // 5) React to sensors: red header when the GPU runs hot
        every(1000, () => {
          const header = el("Header bar");
          const gpu = sensor("GPUTEMP");
          if (header && gpu !== null) header.fillColor = gpu > 80 ? "#CC3333" : "#9999FF";
        });

        // 6) Text grid (the "+ Grid" layer): rows and columns are numbered from 1
        //      g.setRowColor(row, "#FFFFFF")      color a whole row ("#00000000" hides it, null = normal)
        //      g.setCellColor(row, col, color)    color one cell
        //      g.setCell(row, col, value)         change one cell (text or a number)
        //      g.getCell(row, col)                read a cell
        //      g.scramble(count)                  new random digits in that many cells
        //      g.rows, g.columns                  size of the grid
        //    A cell can also show a live value without any script: type {CPULOAD} or {GPUTEMP} in the grid's text.
        let highlight = 1;
        every(1500, () => {
          const g = el("Text grid");
          if (!g) return;
          g.setRowColor(highlight, null);                    // previous row back to normal
          highlight = highlight % g.rows + 1;                // next row, wrapping around
          g.setRowColor(highlight, "#FFFFFF");               // highlight it
          g.scramble(8);                                     // computer "thinking"
          g.setCell(1, 1, sensor("CPULOAD")?.toFixed(0) ?? "--");  // real CPU usage in the top-left cell
        });
        """;
}
