using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace SamaLcd.Themes;

public sealed class WeatherSettings
{
    public bool Enabled { get; set; }
    /// <summary>Display name of the chosen place, e.g. "Berlin, Germany".</summary>
    public string? Place { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public bool Fahrenheit { get; set; }
    public int RefreshMinutes { get; set; } = 20;
}

/// <summary>
/// Current weather from Open-Meteo (free, no API key). Only rounded coordinates of the chosen place are
/// sent. Values are kept if a refresh fails, so the screens never go blank because the network dropped.
/// </summary>
public sealed class WeatherService : IDisposable
{
    public sealed record Place(string Name, string? Region, string? Country, double Latitude, double Longitude)
    {
        public string Display => string.Join(", ", new[] { Name, Region, Country }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
    }

    private static readonly HttpClient Http = CreateClient();
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _stop;
    private volatile Dictionary<string, double> _values = [];
    private volatile Dictionary<string, string> _texts = [];

    public WeatherSettings Settings { get; set; }
    public DateTime? LastUpdate { get; private set; }
    public string? LastError { get; private set; }
    public Action<string>? Log { get; set; }
    public event Action? Updated;

    public WeatherService(WeatherSettings settings)
    {
        Settings = settings;
        _thread = new Thread(Run) { IsBackground = true, Name = "Weather" };
        _thread.Start();
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SamaLcd/1.0");
        return c;
    }

    public double? Value(string key) => _values.TryGetValue(key, out var v) ? v : null;
    public string? Text(string key) => _texts.TryGetValue(key, out var v) ? v : null;

    /// <summary>Fetch now (after settings changed).</summary>
    public void Refresh() => _wake.Set();

    private void Run()
    {
        while (!_stop)
        {
            TimeSpan wait;
            if (!Settings.Enabled || Settings.Place == null)
            {
                _values = [];
                _texts = [];
                wait = TimeSpan.FromMinutes(5);
            }
            else
            {
                try
                {
                    Fetch().GetAwaiter().GetResult();
                    LastError = null;
                    wait = TimeSpan.FromMinutes(Math.Max(10, Settings.RefreshMinutes));
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    Log?.Invoke($"weather: {ex.Message}");
                    wait = TimeSpan.FromMinutes(2);
                }
            }
            Updated?.Invoke();
            _wake.WaitOne(wait);
        }
    }

    private async Task Fetch()
    {
        var s = Settings;
        string lat = Math.Round(s.Latitude, 2).ToString(CultureInfo.InvariantCulture);
        string lon = Math.Round(s.Longitude, 2).ToString(CultureInfo.InvariantCulture);
        string url = "https://api.open-meteo.com/v1/forecast" +
                     $"?latitude={lat}&longitude={lon}" +
                     "&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,is_day" +
                     "&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto" +
                     (s.Fahrenheit ? "&temperature_unit=fahrenheit&wind_speed_unit=mph" : "&wind_speed_unit=kmh");
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var cur = doc.RootElement.GetProperty("current");
        var daily = doc.RootElement.GetProperty("daily");
        double D(JsonElement e, string p) => e.GetProperty(p).GetDouble();
        double First(JsonElement e, string p) => e.GetProperty(p)[0].GetDouble();

        int code = cur.GetProperty("weather_code").GetInt32();
        bool day = cur.GetProperty("is_day").GetInt32() == 1;
        double temp = D(cur, "temperature_2m");
        double wind = D(cur, "wind_speed_10m");
        string windUnit = s.Fahrenheit ? "mph" : "km/h";
        string text = Describe(code);

        _values = new Dictionary<string, double>
        {
            ["WEATHER_TEMP"] = temp,
            ["WEATHER_FEELS"] = D(cur, "apparent_temperature"),
            ["WEATHER_HIGH"] = First(daily, "temperature_2m_max"),
            ["WEATHER_LOW"] = First(daily, "temperature_2m_min"),
            ["WEATHER_HUMIDITY"] = D(cur, "relative_humidity_2m"),
            ["WEATHER_WIND"] = wind,
            ["WEATHER_CODE"] = code,
            ["WEATHER_ISDAY"] = day ? 1 : 0,
        };
        _texts = new Dictionary<string, string>
        {
            ["WEATHER_TEXT"] = text,
            ["WEATHER_PLACE"] = s.Place?.Split(',')[0].Trim() ?? "",
            ["WEATHER_WIND"] = $"{wind:0} {windUnit}",
            // SAMA's single "Weather" field: condition + temperature
            ["Weather"] = $"{text} {temp:0}°",
        };
        LastUpdate = DateTime.Now;
    }

    /// <summary>Find places by name (Open-Meteo geocoding).</summary>
    public static async Task<List<Place>> Search(string name)
    {
        string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(name)}&count=10&language=en&format=json";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var list = new List<Place>();
        if (!doc.RootElement.TryGetProperty("results", out var results)) return list;
        foreach (var r in results.EnumerateArray())
        {
            string? S(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            list.Add(new Place(S("name") ?? "?", S("admin1"), S("country"), r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble()));
        }
        return list;
    }

    /// <summary>Short English text for a WMO weather code.</summary>
    public static string Describe(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 or 63 => "Rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 or 73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 => "Showers",
        82 => "Heavy showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        96 or 99 => "Thunderstorm, hail",
        _ => "—",
    };

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
    }
}
