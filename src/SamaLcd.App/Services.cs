using System.IO;
using SamaLcd.Themes;

namespace SamaLcd.App;

/// <summary>Process-wide services shared by all screens.</summary>
public static class Services
{
    private static SensorHub? _sensors;

    public static SensorHub Sensors => _sensors ?? throw new InvalidOperationException("sensors not started");

    public static WeatherService? Weather { get; private set; }

    public static void StartWeather(WeatherSettings settings)
    {
        Weather = new WeatherService(settings) { Log = Log.Write };
        if (_sensors != null) _sensors.Weather = Weather;
    }

    public static void StartSensors(Dictionary<string, string> overrides)
    {
        _sensors = new SensorHub { Overrides = overrides, Log = Log.Write };
        int updates = 0;
        _sensors.Updated += () =>
        {
            // write a sensor list once values are populated, to help with overrides
            if (++updates == 3)
            {
                try { File.WriteAllText(Path.Combine(AppSettings.Folder, "sensors.txt"), _sensors.Dump()); }
                catch (Exception ex) { Log.Write($"sensors.txt: {ex.Message}"); }
            }
        };
        _sensors.Start();
    }

    public static void StartFps()
    {
        var fps = FpsMonitor.TryStart(Log.Write);
        if (_sensors != null) _sensors.Fps = fps;
    }

    public static void StopSensors()
    {
        _sensors?.Fps?.Dispose();
        Weather?.Dispose();
        _sensors?.Dispose();
    }
}
