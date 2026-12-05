using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DITAP.Services;

/// <summary>Настройки хранятся в settings.json рядом с exe. После правки — перезапустить приложение.</summary>
public sealed class AppSettings
{
    public string City { get; set; } = "Владивосток";
    public string Country { get; set; } = "Россия";
    public string CountryCode { get; set; } = "RU";
    public double Latitude { get; set; } = 43.1155;
    public double Longitude { get; set; } = 131.8855;

    /// <summary>Непрозрачность фона островка (0..1). С включённым Blur лучше 0.4–0.55.</summary>
    public double Opacity { get; set; } = 0.82;

    /// <summary>Цвет стекла островка, дока и трея (HEX).</summary>
    public string GlassColor { get; set; } = "#0E0E12";
    /// <summary>Акцентный цвет: прогресс трека, значок уведомлений, элементы настроек (HEX).</summary>
    public string AccentColor { get; set; } = "#3D8BFD";
    /// <summary>Цвет полосок эквалайзера: "Artwork" — из обложки, "Accent" — акцентный.</summary>
    public string EqualizerColor { get; set; } = "Artwork";

    /// <summary>Экспериментально: размытие того, что под островком (как у Apple).</summary>
    public bool Blur { get; set; } = false;

    /// <summary>Отступ от верхнего края экрана, в пикселях (DIP).</summary>
    public double TopOffset { get; set; } = 6;

    public bool HideInFullscreen { get; set; } = true;
    public int WeatherRefreshMinutes { get; set; } = 15;
    public int NotificationSeconds { get; set; } = 5;

    /// <summary>
    /// Как островок ведёт себя относительно окон:
    /// "Smart"   — прячется, когда его перекрывает окно; появляется при наведении курсора и при уведомлениях;
    /// "Desktop" — всегда под окнами, как виджет рабочего стола;
    /// "Topmost" — всегда поверх всех окон.
    /// </summary>
    public string IslandLayer { get; set; } = "Smart";

    // ── Док вместо панели задач ──
    public bool DockEnabled { get; set; } = true;
    public bool DockHideTaskbar { get; set; } = true;
    /// <summary>Размер ячейки дока — от него зависит высота панели.</summary>
    public double DockIconSize { get; set; } = 44;
    /// <summary>Размер самих значков приложений относительно ячейки (0.5–1). Панель при этом не меняется.</summary>
    public double DockAppIconScale { get; set; } = 0.74;
    /// <summary>"Own" — свой выпадающий трей; "System" — системное окно Windows (через панель задач).</summary>
    public string DockTrayMode { get; set; } = "Own";
    public double DockBottomOffset { get; set; } = 10;
    /// <summary>
    /// Автоскрытие дока:
    /// "Smart"  — уезжает вниз, когда мешает окну (браузер на весь экран); появляется у нижнего края;
    /// "Always" — всегда спрятан, появляется у нижнего края;
    /// "Never"  — всегда виден, развёрнутые окна заканчиваются над доком.
    /// </summary>
    public string DockHideMode { get; set; } = "Smart";
    /// <summary>Для режима "Never": резервировать место внизу под док.</summary>
    public bool DockReserveSpace { get; set; } = true;
    /// <summary>Закреплённые приложения: пути к .lnk или .exe. При первом запуске импортируются с панели задач.</summary>
    public List<string>? DockPinned { get; set; }

    // служебное: чтобы вернуть панель задач в исходное состояние даже после аварийного выхода
    public bool NativeTaskbarHiddenByUs { get; set; }
    public bool TaskbarWasAutoHide { get; set; }

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // чтобы кириллица была читаемой
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new();
        }
        catch { /* битый файл — берём значения по умолчанию */ }

        var s = new AppSettings();
        s.Save();
        return s;
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions)); }
        catch { /* папка может быть только для чтения — не критично */ }
    }
}
