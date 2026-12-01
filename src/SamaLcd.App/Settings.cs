using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SamaLcd.Core;

namespace SamaLcd.App;

public enum ContentKind { Clock, Image, Theme }

/// <summary>A reusable video file on a screen ("samalcd_slot{Slot}.mp4") and which video it holds.</summary>
public sealed class VideoSlot
{
    public int Slot { get; set; }
    public string Id { get; set; } = "";
    public DateTime LastUsed { get; set; }
}

/// <summary>Per-screen background override applied on top of the selected theme.</summary>
public enum BackgroundMode { Theme, Color, Image, Video }

public sealed class DeviceSettings
{
    /// <summary>USB VID/PID ("VID_1D6B&amp;PID_A080") identifying the screen model.</summary>
    public string UsbId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public byte Brightness { get; set; } = 157;
    public PanelRotation? Rotation { get; set; }
    public ContentKind Content { get; set; } = ContentKind.Clock;
    public string? ImagePath { get; set; }
    /// <summary>Theme folder name inside <see cref="AppSettings.ThemesFolder"/>, or an absolute folder path.</summary>
    public string? Theme { get; set; }
    /// <summary>Rotate stored videos 180° on the screen (SAMA's imgFlip). Null = model default (on for the 8" case).</summary>
    public bool? FlipVideo { get; set; }

    /// <summary>Replace the theme's background on this screen.</summary>
    public BackgroundMode BackgroundMode { get; set; } = BackgroundMode.Theme;
    public string? BackgroundColor { get; set; }
    public string? BackgroundImage { get; set; }
    public string? BackgroundVideo { get; set; }

    /// <summary>Videos stored on the screen. The protocol cannot delete files, so a fixed set of slots is
    /// overwritten least-recently-used first, keeping the screen's storage bounded.</summary>
    public List<VideoSlot> VideoSlots { get; set; } = [];
}

public sealed class AppSettings
{
    public List<DeviceSettings> Devices { get; set; } = [];

    /// <summary>Turn the screens off when Windows turns the monitors off.</summary>
    public bool OffWithMonitors { get; set; } = true;

    /// <summary>Soft-restart screens on every connect (clears stuck render states).</summary>
    public bool RestartOnConnect { get; set; } = true;

    [JsonIgnore]
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SamaLcd");

    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "settings.json");

    [JsonIgnore]
    public static string ThemesFolder => Path.Combine(Folder, "themes");

    /// <summary>Sensor overrides: SAMA data name (e.g. WATERPUMP) -> LibreHardwareMonitor sensor identifier.
    /// See sensors.txt in the settings folder for the identifiers.</summary>
    public Dictionary<string, string> SensorOverrides { get; set; } = [];

    /// <summary>Editor shows font sizes in points instead of pixels.</summary>
    public bool EditorFontPoints { get; set; }

    /// <summary>Weather location and units (Settings window).</summary>
    public SamaLcd.Themes.WeatherSettings Weather { get; set; } = new();

    /// <summary>Optional path to ffmpeg.exe (otherwise PATH, then SAMA's copy).</summary>
    public string? FfmpegPath { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception ex)
        {
            Log.Write($"settings: could not read {FilePath}: {ex.Message}; using defaults");
        }
        return new();
    }

    /// <summary>Guards saving and changes made from device worker threads.</summary>
    public static readonly object SaveLock = new();

    public void Save()
    {
        lock (SaveLock) SaveUnlocked();
    }

    private void SaveUnlocked()
    {
        Directory.CreateDirectory(Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public DeviceSettings For(DeviceProfile profile)
    {
        var s = Devices.FirstOrDefault(d => d.UsbId.Equals(profile.UsbId, StringComparison.OrdinalIgnoreCase));
        if (s == null)
        {
            s = new DeviceSettings { UsbId = profile.UsbId, Name = profile.Name };
            Devices.Add(s);
        }
        return s;
    }
}

public static class Log
{
    private static readonly object Lock = new();
    public static string FilePath => Path.Combine(AppSettings.Folder, "log.txt");

    public static void Write(string msg)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Folder);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2_000_000)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
            catch { /* logging must never crash the app */ }
        }
    }
}
