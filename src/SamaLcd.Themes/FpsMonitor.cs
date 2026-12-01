using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace SamaLcd.Themes;

/// <summary>
/// Frame rate of the foreground app from Windows' own present events (ETW), like PresentMon — no
/// overlay, no injection, no RivaTuner. Needs administrator rights.
///
/// Per process and per second, FPS is the highest count among several "one event per frame" sources
/// (DXGI Present_Start, D3D9 Present_Start, and the graphics kernel's present/flip events, which also
/// cover Vulkan and OpenGL). Each source fires at most once per frame, so taking the maximum never
/// double counts. Event IDs verified on this PC: a 165 Hz DXGI app produced DXGI 42, DxgKrnl 184 and
/// DxgKrnl 215 at exactly 165/s.
/// </summary>
public sealed class FpsMonitor : IDisposable
{
    private const string SessionName = "SamaLcd-FPS";
    private static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnl = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    // source index per (provider, event id)
    private const int SrcDxgi = 0, SrcD3D9 = 1, SrcKrnlPresent = 2, SrcKrnlHistory = 3, SrcKrnlFlip = 4, SrcKrnlFlipMpo = 5, Sources = 6;

    private readonly TraceEventSession _session;
    private readonly Thread _thread;
    private readonly Timer _timer;
    /// <summary>Event timestamps (UTC ticks) per process and source. ETW delivers events in ~1 s
    /// batches, so FPS is computed from the events' own timestamps, not from arrival time.</summary>
    private readonly ConcurrentDictionary<int, ConcurrentQueue<long>[]> _times = new();
    private readonly HashSet<int> _ignore = [];
    private volatile Dictionary<int, double> _fps = [];

    /// <summary>Measure over [now - Lag - Window, now - Lag]: late batches still land inside the window.</summary>
    private static readonly long Lag = TimeSpan.FromSeconds(1.2).Ticks, Window = TimeSpan.FromSeconds(2).Ticks;

    /// <summary>Windows shell processes: they present frames too, but an FPS readout for them is noise.</summary>
    private static readonly string[] ShellProcesses =
        ["dwm", "csrss", "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost", "LockApp"];

    public Action<string>? Log { get; set; }

    private FpsMonitor()
    {
        // a session left over from a crash would block ours
        try { TraceEventSession.GetActiveSession(SessionName)?.Stop(); } catch { }
        _session = new TraceEventSession(SessionName) { StopOnDispose = true };
        _session.EnableProvider(Dxgi, TraceEventLevel.Informational, ulong.MaxValue,
            new TraceEventProviderOptions { EventIDsToEnable = [42] });
        _session.EnableProvider(D3D9, TraceEventLevel.Informational, ulong.MaxValue,
            new TraceEventProviderOptions { EventIDsToEnable = [1] });
        _session.EnableProvider(DxgKrnl, TraceEventLevel.Informational, 0x8000000 | 0x1,
            new TraceEventProviderOptions { EventIDsToEnable = [184, 215, 168, 252] });
        _session.Source.AllEvents += OnEvent;
        _thread = new Thread(() =>
        {
            try { _session.Source.Process(); }
            catch (Exception ex) { Log?.Invoke($"fps: trace stopped: {ex.Message}"); }
        })
        { IsBackground = true, Name = "FPS trace" };
        _thread.Start();

        _ignore.Add(Environment.ProcessId);
        RefreshIgnored();

        _timer = new Timer(_ => Roll(), null, 1000, 1000);
    }

    /// <summary>Start tracing, or null if not possible (no admin rights, ETW unavailable).</summary>
    public static FpsMonitor? TryStart(Action<string>? log)
    {
        try
        {
            return new FpsMonitor { Log = log };
        }
        catch (Exception ex)
        {
            log?.Invoke($"fps: cannot start event tracing ({ex.Message}); FPS will show --");
            return null;
        }
    }

    private void OnEvent(TraceEvent e)
    {
        int src;
        if (e.ProviderGuid == Dxgi) src = SrcDxgi;
        else if (e.ProviderGuid == D3D9) src = SrcD3D9;
        else if (e.ProviderGuid == DxgKrnl)
            src = (int)e.ID switch { 184 => SrcKrnlPresent, 215 => SrcKrnlHistory, 168 => SrcKrnlFlip, 252 => SrcKrnlFlipMpo, _ => -1 };
        else return;
        if (src < 0) return;
        var queues = _times.GetOrAdd(e.ProcessID, _ => Enumerable.Range(0, Sources).Select(_ => new ConcurrentQueue<long>()).ToArray());
        queues[src].Enqueue(e.TimeStamp.ToUniversalTime().Ticks);
    }

    private int _rolls;

    private void RefreshIgnored()
    {
        foreach (var name in ShellProcesses)
            foreach (var p in Process.GetProcessesByName(name)) lock (_ignore) _ignore.Add(p.Id);
    }

    /// <summary>Once per second: frames per second per process over a lagged 2 s window.</summary>
    private void Roll()
    {
        long now = DateTime.UtcNow.Ticks, end = now - Lag, start = end - Window;
        var fps = new Dictionary<int, double>();
        foreach (var (pid, queues) in _times)
        {
            int best = 0;
            foreach (var q in queues)
            {
                while (q.TryPeek(out var t) && t < start) q.TryDequeue(out _); // drop old
                int n = 0;
                foreach (var t in q) if (t <= end) n++;
                best = Math.Max(best, n);
            }
            if (best > 0) fps[pid] = best / (Window / (double)TimeSpan.TicksPerSecond);
            else if (queues.All(q => q.IsEmpty)) _times.TryRemove(pid, out _);
        }
        _fps = fps;
        if (++_rolls % 30 == 0) RefreshIgnored(); // shell processes restart now and then
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    /// <summary>Frames per second of the foreground app, or null if it is not presenting frames.</summary>
    public double? ForegroundFps()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int pid);
        lock (_ignore) if (pid == 0 || _ignore.Contains(pid)) return null;
        return _fps.TryGetValue(pid, out var f) && f >= 1 ? f : null;
    }

    /// <summary>All processes currently presenting (pid → fps), for diagnostics.</summary>
    public IReadOnlyDictionary<int, double> AllFps() => _fps;

    public void Dispose()
    {
        _timer.Dispose();
        try { _session.Dispose(); } catch { }
    }
}
