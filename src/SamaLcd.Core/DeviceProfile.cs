namespace SamaLcd.Core;

/// <summary>How the panel's native framebuffer is oriented relative to how it is mounted.</summary>
public enum PanelRotation
{
    /// <summary>Logical image = panel framebuffer.</summary>
    None,
    /// <summary>Logical image is rotated 90° counter-clockwise into the framebuffer
    /// (portrait panel mounted landscape, e.g. the 8" case display).</summary>
    Ccw90,
    /// <summary>Logical image is rotated 90° clockwise into the framebuffer.</summary>
    Cw90,
    Rotate180,
}

/// <summary>Static description of a display model (from SAMA's Version.cs device table).</summary>
public sealed record DeviceProfile(
    string Name,
    ushort Vid,
    ushort Pid,
    int PanelWidth,
    int PanelHeight,
    int DeltaBytesPerPixel,
    byte? OrientationCommand,
    PanelRotation DefaultRotation,
    bool Round)
{
    public string UsbId => $"VID_{Vid:X4}&PID_{Pid:X4}";

    public static readonly DeviceProfile Round21 = new(
        "2.1\" round (480x480)", 0x1D6B, 0x0121, 480, 480,
        DeltaBytesPerPixel: 3, OrientationCommand: null, PanelRotation.None, Round: true);

    public static readonly DeviceProfile Case8 = new(
        "8\" (800x1280)", 0x1D6B, 0xA080, 800, 1280,
        DeltaBytesPerPixel: 4, OrientationCommand: 2, PanelRotation.Ccw90, Round: false);

    // Other models from SAMA's table, unverified on hardware.
    public static readonly DeviceProfile Square28 = new(
        "2.8\" square (320x320)", 0x1D6B, 0x0127, 320, 320, 3, null, PanelRotation.None, false);
    public static readonly DeviceProfile Small24 = new(
        "2.4\" (240x320)", 0x1D6B, 0x0124, 240, 320, 3, null, PanelRotation.None, false);
    public static readonly DeviceProfile Square34 = new(
        "3.4\" (480x480)", 0x1D6B, 0x0134, 480, 480, 3, null, PanelRotation.None, false);
    public static readonly DeviceProfile Square40 = new(
        "4\" (720x720)", 0x1D6B, 0xA040, 720, 720, 4, null, PanelRotation.None, false);

    public static IReadOnlyList<DeviceProfile> Known { get; } =
        [Round21, Case8, Square28, Small24, Square34, Square40];

    public static DeviceProfile? Find(ushort vid, ushort pid) =>
        Known.FirstOrDefault(p => p.Vid == vid && p.Pid == pid);

    /// <summary>Size of the image the user designs for, after applying the rotation.</summary>
    public (int Width, int Height) LogicalSize(PanelRotation rotation) =>
        rotation is PanelRotation.Ccw90 or PanelRotation.Cw90
            ? (PanelHeight, PanelWidth)
            : (PanelWidth, PanelHeight);
}
