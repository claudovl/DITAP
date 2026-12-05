using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DITAP.Services;

public sealed record WeatherInfo(
    double Temperature,
    double FeelsLike,
    double WindSpeed,
    int Code,
    bool IsDay,
    string City)
{
    public string Description => WeatherService.Describe(Code).Text;
    public string Icon => WeatherService.Icon(Code, IsDay);
    public string TempText => WeatherService.FormatTemp(Temperature);
}

/// <summary>Погода с Open-Meteo: бесплатно, без регистрации и API-ключа.</summary>
public sealed class WeatherService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private Timer? _timer;
    private AppSettings _settings = new();

    public WeatherInfo? Current { get; private set; }
    public event Action? Changed;

    public void Start(AppSettings settings)
    {
        _settings = settings;
        var period = TimeSpan.FromMinutes(Math.Max(5, settings.WeatherRefreshMinutes));
        _timer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.Zero, period);
    }

    public void Stop() => _timer?.Dispose();

    /// <summary>Перезапустить с новым интервалом (и сразу обновить).</summary>
    public void Restart()
    {
        Stop();
        Start(_settings);
    }

    public async Task RefreshAsync()
    {
        try
        {
            string lat = _settings.Latitude.ToString(CultureInfo.InvariantCulture);
            string lon = _settings.Longitude.ToString(CultureInfo.InvariantCulture);
            string url = "https://api.open-meteo.com/v1/forecast" +
                         $"?latitude={lat}&longitude={lon}" +
                         "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,is_day" +
                         "&wind_speed_unit=ms&timezone=auto";

            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            var c = doc.RootElement.GetProperty("current");

            Current = new WeatherInfo(
                c.GetProperty("temperature_2m").GetDouble(),
                c.GetProperty("apparent_temperature").GetDouble(),
                c.GetProperty("wind_speed_10m").GetDouble(),
                c.GetProperty("weather_code").GetInt32(),
                c.GetProperty("is_day").GetInt32() == 1,
                _settings.City);

            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Weather failed: {ex.Message}");
        }
    }

    public static string FormatTemp(double t)
    {
        int v = (int)Math.Round(t);
        return (v < 0 ? "−" + (-v) : v.ToString(CultureInfo.InvariantCulture)) + "°";
    }

    // Коды WMO: https://open-meteo.com/en/docs
    public static (string Text, int Group) Describe(int code) => code switch
    {
        0 => ("Ясно", 0),
        1 => ("Преимущественно ясно", 1),
        2 => ("Переменная облачность", 1),
        3 => ("Пасмурно", 2),
        45 or 48 => ("Туман", 3),
        51 or 53 or 55 or 56 or 57 => ("Морось", 4),
        61 or 63 or 65 or 66 or 67 => ("Дождь", 5),
        71 or 73 or 75 or 77 => ("Снег", 6),
        80 or 81 or 82 => ("Ливень", 5),
        85 or 86 => ("Снегопад", 6),
        95 or 96 or 99 => ("Гроза", 7),
        _ => ("—", 2)
    };

    public static string Icon(int code, bool isDay) => Describe(code).Group switch
    {
        0 => isDay ? "☀" : "🌙",
        1 => isDay ? "⛅" : "☁",
        2 => "☁",
        3 => "🌫",
        4 => "🌦",
        5 => "🌧",
        6 => "❄",
        7 => "⛈",
        _ => "☁"
    };
}
