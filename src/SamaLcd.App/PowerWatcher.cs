using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SamaLcd.App;

/// <summary>
/// Hidden window that receives power notifications: system suspend/resume (including Modern Standby
/// via RegisterSuspendResumeNotification) and console display on/off (GUID_CONSOLE_DISPLAY_STATE).
/// Events are raised on the UI thread.
/// </summary>
public sealed class PowerWatcher : IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, int flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterSuspendResumeNotification(nint hRecipient, int flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterSuspendResumeNotification(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public int DataLength;
        public int Data; // DWORD for display state
    }

    private readonly HwndSource _window;
    private readonly nint _displayReg, _suspendReg;
    private bool _suspended;

    /// <summary>System is about to sleep. Handlers must finish quickly (Windows allows ~2 s).</summary>
    public event Action? Suspending;
    public event Action? Resumed;
    /// <summary>true = monitors off, false = on (dimmed counts as on).</summary>
    public event Action<bool>? DisplayStateChanged;

    public PowerWatcher()
    {
        // A real (hidden) top-level window: message-only windows do not get power broadcasts.
        _window = new HwndSource(new HwndSourceParameters("SamaLcdPowerWatcher")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
        });
        _window.AddHook(WndProc);
        var g = GUID_CONSOLE_DISPLAY_STATE;
        _displayReg = RegisterPowerSettingNotification(_window.Handle, ref g, DEVICE_NOTIFY_WINDOW_HANDLE);
        _suspendReg = RegisterSuspendResumeNotification(_window.Handle, DEVICE_NOTIFY_WINDOW_HANDLE);
        Log.Write($"power watcher ready (display reg {(_displayReg != 0)}, suspend reg {(_suspendReg != 0)})");
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WM_POWERBROADCAST) return 0;
        switch ((int)wParam)
        {
            case PBT_APMSUSPEND:
                if (!_suspended)
                {
                    _suspended = true;
                    Log.Write("power: suspend");
                    Suspending?.Invoke();
                }
                break;
            case PBT_APMRESUMESUSPEND:
            case PBT_APMRESUMEAUTOMATIC:
                if (_suspended)
                {
                    _suspended = false;
                    Log.Write($"power: resume (0x{(int)wParam:X})");
                    Resumed?.Invoke();
                }
                break;
            case PBT_POWERSETTINGCHANGE:
                var s = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                if (s.PowerSetting == GUID_CONSOLE_DISPLAY_STATE)
                {
                    bool off = s.Data == 0;
                    Log.Write($"power: display state {s.Data}");
                    DisplayStateChanged?.Invoke(off);
                }
                break;
        }
        handled = true;
        return 1; // TRUE
    }

    public void Dispose()
    {
        if (_displayReg != 0) UnregisterPowerSettingNotification(_displayReg);
        if (_suspendReg != 0) UnregisterSuspendResumeNotification(_suspendReg);
        _window.Dispose();
    }
}
