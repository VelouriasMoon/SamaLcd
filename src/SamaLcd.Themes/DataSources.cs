namespace SamaLcd.Themes;

/// <summary>Catalog of bindable data sources (SAMA data names) with labels and sub-options, for editors.</summary>
public static class DataSources
{
    public sealed record Source(string Key, string Label, string Group, string[]? Subs = null);

    public static readonly string[] TimeFormats = ["h:m", "h:m:s", "h:m_12", "h", "h_12", "m", "s", "AMPM"];
    public static readonly string[] DateFormats = ["Y-M-D", "D", "M", "Y", "M_en", "M/D", "D/M"];
    public static readonly string[] DayFormats = ["Day_en", "Day_upper", "Day_full", "Day_cn"];

    public static IReadOnlyList<Source> All { get; } =
    [
        new("TIME", "Time", "Clock", TimeFormats),
        new("DATE", "Date", "Clock", DateFormats),
        new("DAY", "Day of week", "Clock", DayFormats),

        new("CPULOAD", "CPU usage", "CPU"),
        new("CPUTEMP", "CPU temperature", "CPU"),
        new("CPUCLOCK", "CPU clock (MHz)", "CPU"),
        new("CPUCLOCK_G", "CPU clock (GHz)", "CPU"),
        new("CPUPWR", "CPU power", "CPU"),
        new("CPUVOLTAGE", "CPU voltage", "CPU"),
        new("CPUFAN", "CPU fan", "CPU"),
        new("CPUMODEL", "CPU model", "CPU"),

        new("GPULOAD", "GPU usage", "GPU"),
        new("GPUTEMP", "GPU temperature", "GPU"),
        new("GPUCLOCK", "GPU clock (MHz)", "GPU"),
        new("GPUCLOCK_G", "GPU clock (GHz)", "GPU"),
        new("GPUPWR", "GPU power", "GPU"),
        new("GPUVOLTAGE", "GPU voltage", "GPU"),
        new("GPUFAN", "GPU fan", "GPU"),
        new("GPURAMLOAD", "GPU memory usage", "GPU"),
        new("GPURAM", "GPU memory used (MB)", "GPU"),
        new("GPUVALIDRAM", "GPU memory free (MB)", "GPU"),
        new("GPUMODEL", "GPU model", "GPU"),

        new("RAMLOAD", "RAM usage", "Memory"),
        new("RAM", "RAM used (MB)", "Memory"),
        new("RAM_GB", "RAM used (GB)", "Memory"),
        new("RAMVALID", "RAM free (MB)", "Memory"),
        new("RAMVALID_GB", "RAM free (GB)", "Memory"),
        new("RAMTOTAL", "RAM total (MB)", "Memory"),
        new("RAMTOTAL_GB", "RAM total (GB)", "Memory"),
        new("RAMMODEL", "RAM model", "Memory"),

        new("WATERPUMP", "Pump speed", "Cooling"),
        new("CASEFAN1", "Case fan 1", "Cooling"),
        new("CASEFAN2", "Case fan 2", "Cooling"),

        new("DRVLOAD", "Drive usage (by letter)", "Storage", ["C", "D", "E", "F", "G", "H"]),
        new("HDDTEMP", "Disk temperature (by number)", "Storage", ["1", "2", "3", "4"]),
        new("HDDUSED", "Disk usage (by number)", "Storage", ["1", "2", "3", "4"]),

        new("UPSPEED", "Upload speed", "Network"),
        new("DOWNDSPEED", "Download speed", "Network"),

        new("WEATHER_TEMP", "Temperature", "Weather"),
        new("WEATHER_FEELS", "Feels like", "Weather"),
        new("WEATHER_HIGH", "Today's high", "Weather"),
        new("WEATHER_LOW", "Today's low", "Weather"),
        new("WEATHER_HUMIDITY", "Humidity", "Weather"),
        new("WEATHER_WIND", "Wind", "Weather"),
        new("WEATHER_TEXT", "Condition", "Weather"),
        new("Weather", "Condition + temperature", "Weather"),
        new("WEATHER_PLACE", "Place name", "Weather"),

        new("FPS", "FPS (game in front)", "Games"),
        new("FRAMETIME", "Frame time", "Games"),

        new("Volume", "System volume", "Other"),
    ];

    public static Source? Find(string key) => All.FirstOrDefault(s => s.Key == key);
}
