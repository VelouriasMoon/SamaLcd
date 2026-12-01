using System.Collections.Concurrent;
using System.Globalization;
using System.Management;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace SamaLcd.Themes;

/// <summary>Read-only view of current sensor values, keyed by SAMA data names (e.g. "CPUTEMP", "DRVLOAD:C").</summary>
public interface ISensorSource
{
    double? Value(string key);
    string? Text(string key);
    /// <summary>Recent samples (oldest first), one per update.</summary>
    IReadOnlyList<double> History(string key);
}

/// <summary>
/// Polls LibreHardwareMonitor once per second on a background thread and maps sensors to SAMA's
/// data names. Requires administrator rights (and the PawnIO driver) for CPU/motherboard sensors.
/// Sensor choices can be overridden with <see cref="Overrides"/>: data name → LHM sensor identifier.
/// </summary>
public sealed class SensorHub : ISensorSource, IDisposable
{
    public const int HistoryLength = 300;

    private readonly Computer _computer;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new(false);
    private volatile Dictionary<string, double> _values = [];
    private volatile Dictionary<string, string> _texts = [];
    private readonly ConcurrentDictionary<string, Queue<double>> _history = new();
    private readonly AudioVolume? _audio = AudioVolume.TryCreate();

    public Dictionary<string, string> Overrides { get; set; } = [];
    public event Action? Updated;
    public Action<string>? Log { get; set; }
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How often disks (SMART temperature/usage) are read. Hard drives can audibly seek when queried.</summary>
    public TimeSpan StorageInterval { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>How often free space of drive letters is refreshed.</summary>
    public TimeSpan DriveSpaceInterval { get; set; } = TimeSpan.FromMinutes(1);
    private DateTime _lastStorage = DateTime.MinValue, _lastDriveSpace = DateTime.MinValue;
    private readonly Dictionary<string, double> _driveSpace = [];

    public SensorHub()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = true,
        };
        _thread = new Thread(Run) { IsBackground = true, Name = "SensorHub" };
    }

    public void Start() => _thread.Start();

    /// <summary>Optional weather provider for WEATHER_* keys and SAMA's "Weather".</summary>
    public WeatherService? Weather { get; set; }

    /// <summary>Optional frame-rate monitor for FPS / FRAMETIME (needs admin).</summary>
    public FpsMonitor? Fps { get; set; }

    private static bool IsWeather(string key) => key.StartsWith("WEATHER_", StringComparison.Ordinal) || key == "Weather";

    public double? Value(string key) => key switch
    {
        "FPS" => Fps?.ForegroundFps(),
        "FRAMETIME" => Fps?.ForegroundFps() is double f && f > 0 ? 1000.0 / f : null,
        _ when IsWeather(key) => Weather?.Value(key),
        _ => _values.TryGetValue(key, out var v) ? v : null,
    };

    public string? Text(string key) =>
        IsWeather(key) ? Weather?.Text(key) : _texts.TryGetValue(key, out var v) ? v : null;
    public IReadOnlyList<double> History(string key) =>
        _history.TryGetValue(key, out var q) ? q.ToArray() : [];

    private void Run()
    {
        try
        {
            _computer.Open();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"sensors: open failed: {ex.Message}");
        }
        var statics = StaticTexts();
        while (!_stop.IsSet)
        {
            try
            {
                // Storage is polled rarely: SMART queries every second made the user's Seagate hard
                // drives seek/park audibly ("brr-tick" every few seconds). Drive temps barely change.
                bool storageDue = DateTime.UtcNow - _lastStorage >= StorageInterval;
                foreach (var hw in _computer.Hardware)
                {
                    if (hw.HardwareType == HardwareType.Storage && !storageDue) continue;
                    UpdateHardware(hw);
                }
                if (storageDue) _lastStorage = DateTime.UtcNow;
                Collect(statics);
                Updated?.Invoke();
            }
            catch (Exception ex)
            {
                Log?.Invoke($"sensors: update failed: {ex.Message}");
            }
            _stop.Wait(Interval);
        }
        _computer.Close();
    }

    private static void UpdateHardware(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) UpdateHardware(sub);
    }

    private static IEnumerable<ISensor> AllSensors(IHardware hw) =>
        hw.Sensors.Concat(hw.SubHardware.SelectMany(AllSensors));

    private void Collect(Dictionary<string, string> statics)
    {
        var v = new Dictionary<string, double>();
        var t = new Dictionary<string, string>(statics);
        var all = _computer.Hardware.SelectMany(h => AllSensors(h).Select(s => (hw: h, s))).ToList();

        static ISensor? Pick(IEnumerable<ISensor> list, SensorType type, params string[] names)
        {
            foreach (var n in names)
            {
                var s = list.FirstOrDefault(x => x.SensorType == type && x.Value.HasValue &&
                                                 x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (s != null) return s;
            }
            foreach (var n in names)
            {
                var s = list.FirstOrDefault(x => x.SensorType == type && x.Value.HasValue &&
                                                 x.Name.Contains(n, StringComparison.OrdinalIgnoreCase));
                if (s != null) return s;
            }
            return null;
        }
        void Set(string key, double? value) { if (value is double d && !double.IsNaN(d)) v[key] = d; }

        // ---- CPU
        var cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu != null)
        {
            var s = AllSensors(cpu).ToList();
            t["CPUMODEL"] = ShortModel(cpu.Name);
            // Task Manager (Windows 10 1903+/11) shows "% Processor Utility", which accounts for boost
            // clocks; LHM's "CPU Total" is plain busy time and reads much lower. Prefer what Task Manager shows.
            Set("CPULOAD", CpuUtility() ?? Pick(s, SensorType.Load, "CPU Total")?.Value);
            Set("CPUTEMP", Pick(s, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core (Tdie)", "Core (Tctl)", "Package", "Core Average")?.Value);
            var clocks = s.Where(x => x.SensorType == SensorType.Clock && x.Value > 0 && x.Name.StartsWith("Core #") && !x.Name.Contains("Effective")).Select(x => (double)x.Value!.Value).ToList();
            if (clocks.Count > 0) Set("CPUCLOCK", clocks.Average());
            Set("CPUPWR", Pick(s, SensorType.Power, "Package", "CPU Package")?.Value);
            Set("CPUVOLTAGE", Pick(s, SensorType.Voltage, "Core (SVI2 TFN)", "CPU Core", "Core")?.Value);
        }

        // ---- GPU (first discrete)
        var gpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                  ?? _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel);
        if (gpu != null)
        {
            var s = AllSensors(gpu).ToList();
            t["GPUMODEL"] = ShortModel(gpu.Name);
            // Task Manager shows the busiest D3D engine (3D, copy, video decode/encode, compute...).
            var engines = s.Where(x => x.SensorType == SensorType.Load && x.Value.HasValue && x.Name.StartsWith("D3D ")).ToList();
            // Windows' "GPU Engine" counters are exactly what Task Manager shows; LHM's D3D sensors
            // stayed near 0 while a game ran the 3D engine at ~90%.
            Set("GPULOAD", GpuEngineUtilization()
                           ?? (engines.Count > 0 ? engines.Max(x => x.Value!.Value) : Pick(s, SensorType.Load, "GPU Core")?.Value));
            Set("GPUTEMP", Pick(s, SensorType.Temperature, "GPU Core", "GPU Hot Spot")?.Value);
            Set("GPUCLOCK", Pick(s, SensorType.Clock, "GPU Core")?.Value);
            Set("GPUPWR", Pick(s, SensorType.Power, "GPU Package", "GPU Power", "GPU Core")?.Value);
            Set("GPUFAN", Pick(s, SensorType.Fan, "GPU", "GPU Fan 1", "Fan")?.Value);
            Set("GPUVOLTAGE", Pick(s, SensorType.Voltage, "GPU Core")?.Value);
            Set("GPURAMLOAD", Pick(s, SensorType.Load, "GPU Memory")?.Value);
            Set("GPURAM", Pick(s, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used")?.Value);
            Set("GPUVALIDRAM", Pick(s, SensorType.SmallData, "GPU Memory Free")?.Value);
        }

        // ---- RAM
        // LHM lists "Virtual Memory" (/vram = commit charge incl. page file) before "Total Memory"
        // (/ram = physical RAM). Task Manager and users mean physical RAM.
        var memories = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Memory).ToList();
        var mem = memories.FirstOrDefault(h => h.Identifier.ToString() == "/ram")
                  ?? memories.FirstOrDefault(h => h.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                  ?? memories.FirstOrDefault(h => !h.Identifier.ToString().Contains("vram", StringComparison.OrdinalIgnoreCase));
        if (mem != null)
        {
            var s = AllSensors(mem).ToList();
            Set("RAMLOAD", Pick(s, SensorType.Load, "Memory")?.Value);
            var used = Pick(s, SensorType.Data, "Memory Used")?.Value;
            var avail = Pick(s, SensorType.Data, "Memory Available")?.Value;
            Set("RAM_GB", used);
            Set("RAMVALID_GB", avail);
            if (used is float u && avail is float a)
            {
                Set("RAMTOTAL_GB", u + a);
                Set("RAM", u * 1024);
                Set("RAMVALID", a * 1024);
                Set("RAMTOTAL", (u + a) * 1024);
            }
        }

        // ---- Motherboard fans / pump
        var fans = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Motherboard)
            .SelectMany(AllSensors).Where(x => x.SensorType == SensorType.Fan && x.Value.HasValue).ToList();
        var cpuFan = fans.FirstOrDefault(f => f.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase));
        var pump = fans.FirstOrDefault(f => f.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase));
        bool msi = _computer.Hardware.Any(h => h.HardwareType == HardwareType.Motherboard &&
                                               (h.Name.Contains("MSI") || h.Name.Contains("MS-7")));
        if (cpuFan == null && pump == null && msi && fans.Count >= 3 && fans[0].Name == "Fan #1")
        {
            // MSI boards with Nuvoton NCT679x: Fan #1 = PUMP_FAN, Fan #2 = CPU_FAN, Fan #3+ = SYS_FAN1..
            // (verified on MPG X570 GAMING EDGE WIFI: ~2500 rpm pump on #1, radiator fans on #2)
            pump = fans[0];
            cpuFan = fans[1];
        }
        var others = fans.Where(f => f != cpuFan && f != pump && f.Value > 0).ToList();
        Set("CPUFAN", (cpuFan ?? others.FirstOrDefault())?.Value);
        Set("WATERPUMP", pump?.Value);
        Set("CASEFAN1", others.Where(f => f != cpuFan).ElementAtOrDefault(cpuFan == null ? 1 : 0)?.Value);
        Set("CASEFAN2", others.Where(f => f != cpuFan).ElementAtOrDefault(cpuFan == null ? 2 : 1)?.Value);

        // ---- Storage: HDDTEMP:n / HDDUSED:n (1-based, enumeration order)
        int disk = 0;
        foreach (var st in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage))
        {
            disk++;
            var s = AllSensors(st).ToList();
            Set($"HDDTEMP:{disk}", Pick(s, SensorType.Temperature, "Temperature", "Composite Temperature")?.Value);
            Set($"HDDUSED:{disk}", Pick(s, SensorType.Load, "Used Space")?.Value);
        }
        if (DateTime.UtcNow - _lastDriveSpace >= DriveSpaceInterval)
        {
            _lastDriveSpace = DateTime.UtcNow;
            _driveSpace.Clear();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && d.DriveType == DriveType.Fixed && d.TotalSize > 0)
                        _driveSpace[$"DRVLOAD:{d.Name[0]}"] = 100.0 * (d.TotalSize - d.TotalFreeSpace) / d.TotalSize;
                }
                catch { }
            }
        }
        foreach (var (k, val) in _driveSpace) v[k] = val;

        // ---- Network (sum over adapters, KB/s)
        double up = 0, down = 0;
        // Windows exposes each adapter several times through filter drivers; count only real adapters
        static bool RealAdapter(IHardware h) =>
            !h.Name.Contains("Filter", StringComparison.OrdinalIgnoreCase) &&
            !h.Name.Contains("QoS", StringComparison.OrdinalIgnoreCase) &&
            !h.Name.Contains("Kernel Debugger", StringComparison.OrdinalIgnoreCase);
        foreach (var n in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Network && RealAdapter(h)))
        {
            var s = AllSensors(n).ToList();
            up += Pick(s, SensorType.Throughput, "Upload Speed")?.Value ?? 0;
            down += Pick(s, SensorType.Throughput, "Download Speed")?.Value ?? 0;
        }
        Set("UPSPEED", up / 1024);
        Set("DOWNDSPEED", down / 1024);

        // ---- Volume (0-100)
        Set("Volume", _audio?.Percent());

        // ---- user overrides: data name -> LHM identifier
        foreach (var (key, id) in Overrides)
        {
            var s = all.FirstOrDefault(x => x.s.Identifier.ToString() == id).s;
            if (s?.Value is float f) v[key] = f;
        }

        // GHz variants
        if (v.TryGetValue("CPUCLOCK", out var cc)) v["CPUCLOCK_G"] = cc / 1000;
        if (v.TryGetValue("GPUCLOCK", out var gc)) v["GPUCLOCK_G"] = gc / 1000;

        foreach (var (k, val) in v)
        {
            var q = _history.GetOrAdd(k, _ => new Queue<double>());
            lock (q)
            {
                q.Enqueue(val);
                while (q.Count > HistoryLength) q.Dequeue();
            }
        }
        _values = v;
        _texts = t;
    }

    /// <summary>Drop vendor prefixes like SAMA does ("AMD Ryzen 7 3700X" -> "Ryzen 7 3700X",
    /// "NVIDIA GeForce RTX 3060" -> "RTX 3060").</summary>
    public static string ShortModel(string name)
    {
        string s = name;
        foreach (var junk in new[] { "(R)", "(TM)", "(tm)", "Processor", "CPU" })
            s = s.Replace(junk, " ");
        int at = s.IndexOf(" @ ", StringComparison.Ordinal);
        if (at > 0) s = s[..at];
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\d+-Core", " ");
        foreach (var prefix in new[] { "NVIDIA ", "AMD ", "Intel ", "GeForce " })
            if (s.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s.TrimStart()[prefix.Length..];
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    private System.Diagnostics.PerformanceCounterCategory? _gpuEngines;
    private Dictionary<string, (long Raw, long Time)> _gpuPrev = [];
    private bool _gpuEnginesFailed;

    /// <summary>
    /// GPU usage like Task Manager: "\GPU Engine(*)\Utilization Percentage" per process and engine,
    /// summed per (adapter, engine type); the busiest engine type wins. One bulk read per update.
    /// </summary>
    private double? GpuEngineUtilization()
    {
        if (_gpuEnginesFailed) return null;
        try
        {
            _gpuEngines ??= new System.Diagnostics.PerformanceCounterCategory("GPU Engine");
            var data = _gpuEngines.ReadCategory();
            var util = data["utilization percentage"];
            if (util == null) return null;
            var next = new Dictionary<string, (long, long)>(util.Count);
            var sums = new Dictionary<string, double>();
            foreach (System.Diagnostics.InstanceData inst in util.Values)
            {
                var cs = inst.Sample;
                next[inst.InstanceName] = (cs.RawValue, cs.TimeStamp100nSec);
                if (!_gpuPrev.TryGetValue(inst.InstanceName, out var prev) || cs.TimeStamp100nSec <= prev.Time) continue;
                double pct = 100.0 * (cs.RawValue - prev.Raw) / (cs.TimeStamp100nSec - prev.Time);
                // instance: pid_1234_luid_0x00000000_0x0000C3F2_phys_0_eng_0_engtype_3D
                string name = inst.InstanceName;
                int l = name.IndexOf("luid_", StringComparison.Ordinal), e = name.IndexOf("engtype_", StringComparison.Ordinal);
                string key = (l >= 0 ? name[l..name.IndexOf("_phys", l, StringComparison.Ordinal)] : "") + "|" + (e >= 0 ? name[(e + 8)..] : name);
                sums[key] = sums.GetValueOrDefault(key) + Math.Max(0, pct);
            }
            _gpuPrev = next;
            return sums.Count == 0 ? null : Math.Clamp(sums.Values.Max(), 0, 100);
        }
        catch (Exception ex)
        {
            _gpuEnginesFailed = true;
            Log?.Invoke($"sensors: GPU Engine counters unavailable ({ex.Message}); using LHM GPU load");
            return null;
        }
    }

    private System.Diagnostics.PerformanceCounter? _cpuUtility;
    private bool _cpuUtilityFailed;

    /// <summary>"\Processor Information(_Total)\% Processor Utility" capped at 100, like Task Manager.</summary>
    private double? CpuUtility()
    {
        if (_cpuUtilityFailed) return null;
        try
        {
            if (_cpuUtility == null)
            {
                _cpuUtility = new System.Diagnostics.PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
                _cpuUtility.NextValue(); // first sample is always 0
                return null;
            }
            return Math.Clamp(_cpuUtility.NextValue(), 0, 100);
        }
        catch (Exception ex)
        {
            _cpuUtilityFailed = true; // counter missing (older Windows) or perf counters disabled
            Log?.Invoke($"sensors: % Processor Utility unavailable ({ex.Message}); using CPU Total");
            return null;
        }
    }

    private static Dictionary<string, string> StaticTexts()
    {
        var t = new Dictionary<string, string>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, PartNumber, Capacity, Speed FROM Win32_PhysicalMemory");
            var sticks = s.Get().Cast<ManagementObject>().ToList();
            if (sticks.Count > 0)
            {
                var first = sticks[0];
                string part = (first["PartNumber"] as string ?? "").Trim();
                string maker = (first["Manufacturer"] as string ?? "").Trim();
                if (maker.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) maker = "";
                double gb = sticks.Sum(x => Convert.ToDouble(x["Capacity"] ?? 0)) / (1L << 30);
                t["RAMMODEL"] = $"{maker} {part}".Trim() is { Length: > 0 } m ? m : $"{gb:0} GB";
            }
        }
        catch { }
        return t;
    }

    /// <summary>Human-readable list of every sensor with its identifier, for choosing overrides.</summary>
    public string Dump()
    {
        var sb = new StringBuilder();
        void Hw(IHardware h, int depth)
        {
            sb.Append(' ', depth * 2).AppendLine($"[{h.HardwareType}] {h.Name}  ({h.Identifier})");
            foreach (var s in h.Sensors)
                sb.Append(' ', depth * 2 + 2).AppendLine(
                    $"{s.SensorType,-12} {s.Name,-32} {s.Value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "-",10}   {s.Identifier}");
            foreach (var sub in h.SubHardware) Hw(sub, depth + 1);
        }
        foreach (var h in _computer.Hardware) Hw(h, 0);
        sb.AppendLine().AppendLine("Mapped values:");
        foreach (var (k, val) in _values.OrderBy(x => x.Key)) sb.AppendLine($"  {k,-14} {val:0.##}");
        foreach (var (k, val) in _texts.OrderBy(x => x.Key)) sb.AppendLine($"  {k,-14} {val}");
        return sb.ToString();
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread.IsAlive) _thread.Join(3000);
    }
}
