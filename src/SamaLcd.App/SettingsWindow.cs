using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SamaLcd.Themes;

namespace SamaLcd.App;

/// <summary>App settings window (weather location and units for now).</summary>
public sealed class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly TextBox _city = new() { MinWidth = 260, Margin = new Thickness(0, 0, 6, 0) };
    private readonly ListBox _results = new() { Height = 150, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock _chosen = new() { Margin = new Thickness(0, 4, 0, 4), FontWeight = FontWeights.SemiBold };
    private readonly CheckBox _enabled = new() { Content = "Show weather on themes", Margin = new Thickness(0, 0, 0, 8) };
    private readonly RadioButton _celsius = new() { Content = "°C / km/h", GroupName = "u", Margin = new Thickness(0, 0, 16, 0) };
    private readonly RadioButton _fahrenheit = new() { Content = "°F / mph", GroupName = "u" };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap };

    public SettingsWindow(AppSettings settings, Action save)
    {
        _settings = settings;
        _save = save;
        Title = "SamaLcd Settings";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = Build();
        Load();
        var weather = Services.Weather;
        if (weather != null) weather.Updated += OnWeatherUpdated;
        Closed += (_, _) => { if (weather != null) weather.Updated -= OnWeatherUpdated; };
    }

    private UIElement Build()
    {
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Weather", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        _enabled.Click += (_, _) => { _settings.Weather.Enabled = _enabled.IsChecked == true; Apply(); };
        root.Children.Add(_enabled);

        root.Children.Add(new TextBlock { Text = "Location (city name):" });
        var search = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var btn = new Button { Content = "Search", Padding = new Thickness(12, 2, 12, 2), IsDefault = true };
        btn.Click += async (_, _) => await Search();
        DockPanel.SetDock(btn, Dock.Right);
        search.Children.Add(btn);
        search.Children.Add(_city);
        root.Children.Add(search);
        _results.MouseDoubleClick += (_, _) => Choose();
        _results.SelectionChanged += (_, _) => Choose();
        root.Children.Add(_results);
        root.Children.Add(_chosen);

        var units = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        _celsius.Click += (_, _) => { _settings.Weather.Fahrenheit = false; Apply(); };
        _fahrenheit.Click += (_, _) => { _settings.Weather.Fahrenheit = true; Apply(); };
        units.Children.Add(_celsius);
        units.Children.Add(_fahrenheit);
        root.Children.Add(units);

        root.Children.Add(_status);
        root.Children.Add(new TextBlock
        {
            Text = "Weather data: Open-Meteo.com (free, no account). Only your chosen place's coordinates (rounded) are sent; the city search sends the name you type.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            FontSize = 11,
            Margin = new Thickness(0, 10, 0, 0),
        });

        var close = new Button { Content = "Close", Width = 90, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), IsCancel = true };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        return root;
    }

    private void Load()
    {
        var w = _settings.Weather;
        _enabled.IsChecked = w.Enabled;
        _celsius.IsChecked = !w.Fahrenheit;
        _fahrenheit.IsChecked = w.Fahrenheit;
        _chosen.Text = w.Place != null ? $"Selected: {w.Place}" : "No location selected yet";
        OnWeatherUpdated();
    }

    private async Task Search()
    {
        var name = _city.Text.Trim();
        if (name.Length < 2) return;
        _status.Text = "Searching…";
        try
        {
            var places = await WeatherService.Search(name);
            _results.ItemsSource = places.Select(p => new ListBoxItem { Content = p.Display, Tag = p }).ToList();
            _status.Text = places.Count == 0 ? "No places found — try a different spelling or a nearby larger city." : "Pick your place from the list.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Search failed: {ex.Message}";
        }
    }

    private void Choose()
    {
        if (_results.SelectedItem is not ListBoxItem { Tag: WeatherService.Place p }) return;
        var w = _settings.Weather;
        w.Place = p.Display;
        w.Latitude = p.Latitude;
        w.Longitude = p.Longitude;
        w.Enabled = true;
        _enabled.IsChecked = true;
        _chosen.Text = $"Selected: {p.Display}";
        Apply();
    }

    private void Apply()
    {
        _save();
        Services.Weather?.Refresh();
        _status.Text = "Updating…";
    }

    private void OnWeatherUpdated()
    {
        Dispatcher.BeginInvoke(() =>
        {
            var w = Services.Weather;
            if (w == null) return;
            if (!_settings.Weather.Enabled || _settings.Weather.Place == null) { _status.Text = "Weather is off."; return; }
            if (w.LastError != null) { _status.Text = $"Last update failed: {w.LastError} (will retry)"; return; }
            if (w.LastUpdate is DateTime t)
                _status.Text = $"Updated {t:HH:mm}: {w.Text("Weather")}  ·  feels {w.Value("WEATHER_FEELS"):0}°  ·  humidity {w.Value("WEATHER_HUMIDITY"):0}%  ·  wind {w.Text("WEATHER_WIND")}";
        });
    }
}
