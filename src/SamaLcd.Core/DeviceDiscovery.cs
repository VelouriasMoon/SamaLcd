using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;

namespace SamaLcd.Core;

public sealed record DiscoveredDevice(string Port, string PnpId, DeviceProfile Profile)
{
    public override string ToString() => $"{Profile.Name} on {Port}";
}

/// <summary>Finds supported displays by USB VID/PID and maps them to their COM port.</summary>
public static partial class DeviceDiscovery
{
    [GeneratedRegex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPid();

    [GeneratedRegex(@"\((COM\d+)\)")]
    private static partial Regex ComName();

    public static List<DiscoveredDevice> Find()
    {
        var result = new List<DiscoveredDevice>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%' AND Name LIKE '%(COM%'");
        foreach (ManagementObject mo in searcher.Get())
        {
            string pnp = mo["PNPDeviceID"] as string ?? "";
            string name = mo["Name"] as string ?? "";
            var m = VidPid().Match(pnp);
            var c = ComName().Match(name);
            if (!m.Success || !c.Success) continue;
            ushort vid = ushort.Parse(m.Groups[1].Value, NumberStyles.HexNumber);
            ushort pid = ushort.Parse(m.Groups[2].Value, NumberStyles.HexNumber);
            var profile = DeviceProfile.Find(vid, pid);
            if (profile != null) result.Add(new DiscoveredDevice(c.Groups[1].Value, pnp, profile));
        }
        return result.OrderBy(d => d.Port, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
