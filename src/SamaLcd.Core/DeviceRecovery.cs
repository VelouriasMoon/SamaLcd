using System.Diagnostics;
using System.Management;
using System.Security.Principal;

namespace SamaLcd.Core;

/// <summary>
/// After the PC resumes from sleep, Windows can keep a stale USB serial connection to the displays:
/// the device shows "OK" but opening the port fails with ERROR_GEN_FAILURE ("A device attached to the
/// system is not functioning"). Restarting the USB device node fixes it. SAMA does the same with
/// <c>devcon restart "@*VID_xxxx&amp;PID_xxxx\*"</c>. Requires administrator rights.
/// </summary>
public static class DeviceRecovery
{
    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>
    /// Failures that only a USB device restart fixes: ERROR_GEN_FAILURE (31, stale connection after
    /// resume) and ERROR_SEM_TIMEOUT (121, the device stopped reading — writes time out).
    /// </summary>
    public static bool IsStaleDeviceError(Exception ex) =>
        ex is IOException io && (io.HResult & 0xFFFF) is 31 or 121
        || ex is TimeoutException && ex.Message.Contains("write", StringComparison.OrdinalIgnoreCase);

    /// <summary>USB device node IDs (not interfaces) for a model, e.g. USB\VID_1D6B&amp;PID_0121\20080411.</summary>
    public static List<string> DeviceNodes(DeviceProfile profile)
    {
        var ids = new List<string>();
        string prefix = $"USB\\\\{profile.UsbId}\\\\%";
        using var s = new ManagementObjectSearcher($"SELECT PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE '{prefix}'");
        foreach (ManagementObject mo in s.Get())
            if (mo["PNPDeviceID"] is string id) ids.Add(id);
        return ids;
    }

    /// <summary>Restart the device node(s) of a model with pnputil. Returns true if any restart succeeded.</summary>
    public static bool RestartDevice(DeviceProfile profile, Action<string>? log = null)
    {
        if (!IsElevated)
        {
            log?.Invoke($"{profile.Name}: cannot restart device without administrator rights");
            return false;
        }
        bool ok = false;
        foreach (var id in DeviceNodes(profile))
        {
            var psi = new ProcessStartInfo("pnputil.exe", $"/restart-device \"{id}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            log?.Invoke($"{profile.Name}: pnputil restart {id} -> exit {p.ExitCode}: {output.Trim().Replace(Environment.NewLine, " ")}");
            ok |= p.ExitCode == 0 || p.ExitCode == 3010; // 3010 = success, reboot required
        }
        return ok;
    }
}
