using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

/// <summary>
/// Development aid: listen to present-related ETW events for a few seconds and report counts per
/// process and event, to pick the right events for the FPS counter. Needs administrator rights.
/// </summary>
static class FpsProbe
{
    static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    static readonly Guid D3D9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    static readonly Guid DxgKrnl = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    public static int Run(int seconds, string outFile)
    {
        var counts = new Dictionary<(int Pid, string Prov, int Id, string Name), int>();
        using var session = new TraceEventSession("SamaLcd-FpsProbe") { StopOnDispose = true };
        session.EnableProvider(Dxgi, TraceEventLevel.Verbose, ulong.MaxValue);
        session.EnableProvider(D3D9, TraceEventLevel.Verbose, ulong.MaxValue);
        // DxgKrnl is very chatty; keyword 0x8000000 = Present (as used by PresentMon) + 0x1 Base
        session.EnableProvider(DxgKrnl, TraceEventLevel.Informational, 0x8000000 | 0x1);
        session.Source.AllEvents += e =>
        {
            string prov = e.ProviderGuid == Dxgi ? "DXGI" : e.ProviderGuid == D3D9 ? "D3D9" : e.ProviderGuid == DxgKrnl ? "DxgKrnl" : e.ProviderName;
            var key = (e.ProcessID, prov, (int)e.ID, e.EventName);
            lock (counts) counts[key] = counts.GetValueOrDefault(key) + 1;
        };
        var t = new Thread(() => session.Source.Process()) { IsBackground = true };
        t.Start();
        Thread.Sleep(seconds * 1000);
        session.Stop();
        t.Join(3000);

        var names = new Dictionary<int, string>();
        string Name(int pid)
        {
            if (names.TryGetValue(pid, out var n)) return n;
            try { n = Process.GetProcessById(pid).ProcessName; } catch { n = "?"; }
            return names[pid] = n;
        }
        using var w = new StreamWriter(outFile);
        w.WriteLine($"present events over {seconds}s (count/s) — foreground pid {Foreground()}");
        lock (counts)
        {
            foreach (var g in counts.Where(kv => kv.Value >= seconds).OrderByDescending(kv => kv.Value).Take(80))
                w.WriteLine($"{g.Key.Pid,7} {Name(g.Key.Pid),-24} {g.Key.Prov,-8} id {g.Key.Id,4} {g.Key.Name,-40} {g.Value / (double)seconds,8:0.0}/s");
        }
        Console.WriteLine($"wrote {outFile}");
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    static uint Foreground() { GetWindowThreadProcessId(GetForegroundWindow(), out var pid); return pid; }
}
