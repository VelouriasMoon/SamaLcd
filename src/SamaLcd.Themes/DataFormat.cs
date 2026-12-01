using System.Globalization;

namespace SamaLcd.Themes;

/// <summary>Turns a <see cref="DataBinding"/> into display text and a 0..1 ratio (for gauges).</summary>
public static class DataFormat
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");

    public static bool IsClock(string source) => source is "TIME" or "DATE" or "DAY";

    public static string Key(DataBinding b) =>
        b.Source is "DRVLOAD" or "HDDTEMP" or "HDDUSED" && !string.IsNullOrEmpty(b.Sub)
            ? $"{b.Source}:{b.Sub}" : b.Source;

    /// <summary>Display text, e.g. "54°", "37%", "4.2GHz", "14:05".</summary>
    public static string Text(DataBinding b, ISensorSource s, DateTime now)
    {
        if (IsClock(b.Source)) return ClockText(b, now);
        var text = s.Text(Key(b));
        if (text != null) return text;
        var v = s.Value(Key(b));
        if (v is null) return "--";
        double val = v.Value;
        if (IsTemp(b.Source) && b.Fahrenheit) val = val * 9 / 5 + 32;
        var (num, unit) = Number(b.Source, val);
        return b.ShowUnit ? num + unit : num;
    }

    private static (string Num, string Unit) Number(string src, double v) => src switch
    {
        "CPUCLOCK_G" or "GPUCLOCK_G" => (v.ToString("0.0", En), "GHz"),
        "CPUCLOCK" or "GPUCLOCK" => (v.ToString("0", En), "MHz"),
        "CPUPWR" or "GPUPWR" => (v.ToString("0", En), "W"),
        "CPUVOLTAGE" or "GPUVOLTAGE" => (v.ToString("0.00", En), "V"),
        "CPUFAN" or "GPUFAN" or "WATERPUMP" or "CASEFAN1" or "CASEFAN2" => (v.ToString("0", En), "RPM"),
        "RAM" or "RAMVALID" or "RAMTOTAL" or "GPURAM" or "GPUVALIDRAM" => (v.ToString("0", En), "MB"),
        "RAM_GB" or "RAMVALID_GB" or "RAMTOTAL_GB" => (v.ToString("0.0", En), "GB"),
        "UPSPEED" or "DOWNDSPEED" => v >= 1024 ? ((v / 1024).ToString("0.0", En), "MB/s") : (v.ToString("0", En), "KB/s"),
        "FPS" => (v.ToString("0", En), "FPS"),
        "FRAMETIME" => (v.ToString("0.0", En), "ms"),
        "WEATHER_TEMP" or "WEATHER_FEELS" or "WEATHER_HIGH" or "WEATHER_LOW" => (v.ToString("0", En), "°"),
        "WEATHER_HUMIDITY" => (v.ToString("0", En), "%"),
        "WEATHER_CODE" or "WEATHER_ISDAY" => (v.ToString("0", En), ""),
        _ when IsTemp(src) => (v.ToString("0", En), "°"),
        _ => (v.ToString("0", En), "%"),
    };

    private static bool IsTemp(string src) => src is "CPUTEMP" or "GPUTEMP" or "HDDTEMP";

    private static string ClockText(DataBinding b, DateTime now)
    {
        string sub = b.Sub ?? "";
        return b.Source switch
        {
            "TIME" => sub switch
            {
                "h:m:s" => now.ToString("HH:mm:ss", En),
                "h" => now.ToString("HH", En),
                "h_12" => now.ToString("hh", En),
                "m" => now.ToString("mm", En),
                "s" => now.ToString("ss", En),
                "h:m_12" => now.ToString("hh:mm", En),
                "AMPM" => now.ToString("tt", En),
                _ => now.ToString("HH:mm", En),
            },
            "DATE" => sub switch
            {
                "D" => now.ToString("dd", En),
                "M" => now.ToString("MM", En),
                "Y" => now.ToString("yyyy", En),
                "M_en" => now.ToString("MMM", En).ToUpperInvariant(),
                "M/D" => now.ToString("MM/dd", En),
                "D/M" => now.ToString("dd/MM", En),
                _ => now.ToString("yyyy-MM-dd", En),
            },
            "DAY" => sub switch
            {
                "Day_cn" => "星期" + "日一二三四五六"[(int)now.DayOfWeek],
                "Day_full" => now.ToString("dddd", En),
                "Day_upper" => now.ToString("ddd", En).ToUpperInvariant(),
                _ => now.ToString("ddd", En),
            },
            _ => "",
        };
    }

    /// <summary>Value scaled to 0..1 using the binding's (or the source's default) range.</summary>
    public static double Ratio(DataBinding b, ISensorSource s, DateTime now)
    {
        if (IsClock(b.Source)) return ClockRatio(b, now);
        var v = s.Value(Key(b));
        if (v is null) return 0;
        var (min, max) = Range(b, s);
        return max > min ? Math.Clamp((v.Value - min) / (max - min), 0, 1) : 0;
    }

    public static (double Min, double Max) Range(DataBinding b, ISensorSource s)
    {
        double max = b.Max ?? b.Source switch
        {
            "CPUCLOCK" => 5000,
            "GPUCLOCK" => 2500,
            "CPUCLOCK_G" => 5,
            "GPUCLOCK_G" => 2.5,
            "CPUPWR" => 150,
            "GPUPWR" => 250,
            "CPUVOLTAGE" or "GPUVOLTAGE" => 1.6,
            "CPUFAN" or "GPUFAN" or "CASEFAN1" or "CASEFAN2" => 3000,
            "WATERPUMP" => 4000,
            "RAM" or "RAMVALID" => s.Value("RAMTOTAL") ?? 32768,
            "RAM_GB" or "RAMVALID_GB" => s.Value("RAMTOTAL_GB") ?? 32,
            "GPURAM" or "GPUVALIDRAM" => (s.Value("GPURAM") ?? 0) + (s.Value("GPUVALIDRAM") ?? 0) is > 0 and var g ? g : 12288,
            "UPSPEED" or "DOWNDSPEED" => 10240,
            "FPS" => 240,
            "FRAMETIME" => 50,
            "WEATHER_TEMP" or "WEATHER_FEELS" or "WEATHER_HIGH" or "WEATHER_LOW" => 40,
            "WEATHER_WIND" => 80,
            _ => 100,
        };
        return (b.Min ?? 0, max);
    }

    private static double ClockRatio(DataBinding b, DateTime now) => (b.Source, b.Sub) switch
    {
        ("TIME", "h_12" or "h") => ((now.Hour % 12) + now.Minute / 60.0) / 12.0,
        ("TIME", "m") => (now.Minute + now.Second / 60.0) / 60.0,
        ("TIME", "s") => now.Second / 60.0,
        ("TIME", _) => now.TimeOfDay.TotalHours / 24.0,
        ("DATE", "M") => (now.Month - 1) / 12.0,
        ("DATE", "D") => (now.Day - 1) / (double)DateTime.DaysInMonth(now.Year, now.Month),
        ("DAY", _) => (int)now.DayOfWeek / 7.0,
        _ => 0,
    };
}
