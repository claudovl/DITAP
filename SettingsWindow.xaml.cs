using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DITAP.Services;

namespace DITAP;

public partial class SettingsWindow : Window
{
    private sealed record CountryItem(string Code, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record CityItem(string Name, string Region, string Country, string CountryCode, double Lat, double Lon)
    {
        public string Display => string.Join(", ", new[] { Name, Region, Country }.Where(s => !string.IsNullOrWhiteSpace(s)));
        public override string ToString() => Display;
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly AppSettings _s = App.Settings;
    private readonly double _originalOpacity;
    private readonly string _originalGlass, _originalAccent, _originalEq;

    private static readonly (string Name, string Hex)[] GlassPresets =
    {
        ("Графит", "#0E0E12"), ("Полночь", "#0B1530"), ("Баклажан", "#1E0F2E"), ("Изумруд", "#0A2A22"),
        ("Бордо", "#2E0B12"), ("Шоколад", "#2A1A10"), ("Серебро", "#D9DCE3"), ("Белый", "#F5F5F7")
    };
    private static readonly (string Name, string Hex)[] AccentPresets =
    {
        ("Синий", "#3D8BFD"), ("Фиолетовый", "#A66CFF"), ("Розовый", "#FF5C8A"), ("Красный", "#FF453A"),
        ("Оранжевый", "#FF9F0A"), ("Жёлтый", "#FFD60A"), ("Зелёный", "#32D74B"), ("Бирюзовый", "#40C8E0"), ("Белый", "#F2F2F7")
    };
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private CancellationTokenSource? _searchCts;
    private bool _suppressSearch;
    private bool _ready;   // значения загружены — можно показывать предпросмотр
    private bool _saved;

    // выбранное место (меняется только когда пользователь выбрал город из списка)
    private string _city, _country, _countryCode;
    private double _lat, _lon;

    public SettingsWindow()
    {
        InitializeComponent();

        _originalOpacity = _s.Opacity;
        _originalGlass = _s.GlassColor;
        _originalAccent = _s.AccentColor;
        _originalEq = _s.EqualizerColor;
        _city = _s.City; _country = _s.Country; _countryCode = _s.CountryCode;
        _lat = _s.Latitude; _lon = _s.Longitude;

        FrameFill.Color = Color.FromArgb((byte)Math.Clamp(_s.Opacity * 255 + 50, 200, 250), 0x14, 0x14, 0x18);

        LoadCountries();
        LoadValues();

        _ready = true;
        Closed += (_, _) =>
        {
            if (_saved) return;
            // закрыли без сохранения — откатить предпросмотр прозрачности
            // закрыли без сохранения — откатить предпросмотр
            var glass = Theme.Parse(_originalGlass, Theme.DefaultGlass);
            var accent = Theme.Parse(_originalAccent, Theme.DefaultAccent);
            App.Island?.PreviewAppearance(_originalOpacity, glass, accent, _originalEq == "Accent");
            App.DockWin?.PreviewAppearance(_originalOpacity, glass);
        };

        _searchDebounce.Tick += async (_, _) => { _searchDebounce.Stop(); await SearchCityAsync(); };
        Nav.SelectedIndex = 0;
        FooterHint.Text = "Прозрачность меняется сразу. Если нужно, программа перезапустится после сохранения.";
    }

    // ───────────────────────── Загрузка ─────────────────────────

    private void LoadCountries()
    {
        var list = new List<CountryItem> { new("", "Любая страна") };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var regions = new List<CountryItem>();

        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var r = new RegionInfo(culture.Name);
                string code = r.TwoLetterISORegionName;
                if (code.Length != 2 || !char.IsLetter(code[0]) || !char.IsLetter(code[1])) continue;
                if (seen.Add(code)) regions.Add(new CountryItem(code.ToUpperInvariant(), r.DisplayName));
            }
            catch { /* у некоторых культур нет региона */ }
        }

        var cmp = StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), true);
        list.AddRange(regions.OrderBy(c => c.Name, cmp));
        CountryBox.ItemsSource = list;
        CountryBox.SelectedItem = list.FirstOrDefault(c => string.Equals(c.Code, _s.CountryCode, StringComparison.OrdinalIgnoreCase)) ?? list[0];
    }

    private void LoadValues()
    {
        UpdateCurrentLocation();
        WeatherInterval.Value = Math.Clamp(_s.WeatherRefreshMinutes, 5, 60);

        OpacitySlider.Value = Math.Clamp(_s.Opacity, 0.15, 1);
        BuildSwatches(GlassSwatches, GlassPresets, GlassHex);
        BuildSwatches(AccentSwatches, AccentPresets, AccentHex);
        GlassHex.Text = Theme.ToHex(Theme.Parse(_s.GlassColor, Theme.DefaultGlass));
        AccentHex.Text = Theme.ToHex(Theme.Parse(_s.AccentColor, Theme.DefaultAccent));
        SelectByTag(EqColorBox, _s.EqualizerColor, "Artwork");
        ApplyAccentToThisWindow(Theme.Parse(_s.AccentColor, Theme.DefaultAccent));
        BlurToggle.IsChecked = _s.Blur;

        SelectByTag(LayerBox, _s.IslandLayer, "Smart");
        TopOffsetSlider.Value = Math.Clamp(_s.TopOffset, 0, 40);
        NotifySlider.Value = Math.Clamp(_s.NotificationSeconds, 2, 15);
        FullscreenToggle.IsChecked = _s.HideInFullscreen;

        DockToggle.IsChecked = _s.DockEnabled;
        HideTaskbarToggle.IsChecked = _s.DockHideTaskbar;
        DockSizeSlider.Value = Math.Clamp(_s.DockIconSize, 32, 72);
        IconScaleSlider.Value = Math.Clamp(_s.DockAppIconScale, 0.5, 1);
        DockOffsetSlider.Value = Math.Clamp(_s.DockBottomOffset, 0, 40);
        SelectByTag(HideModeBox, _s.DockHideMode, "Smart");
        SelectByTag(TrayModeBox, _s.DockTrayMode, "Own");

        AutostartToggle.IsChecked = AutoStart.IsEnabled;
        NotifyStatus.Text = App.Notifications.Status;
        string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
        VersionText.Text = "DITAP, версия " + ver;
        AboutVersion.Text = "Версия " + ver + " · островок и док для Windows 10/11";
    }

    private static void SelectByTag(ComboBox box, string value, string fallback)
    {
        var items = box.Items.OfType<ComboBoxItem>().ToList();
        box.SelectedItem = items.FirstOrDefault(i => string.Equals((string)i.Tag, value, StringComparison.OrdinalIgnoreCase))
                           ?? items.FirstOrDefault(i => (string)i.Tag == fallback);
    }

    private static string TagOf(ComboBox box, string fallback) =>
        (box.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private void UpdateCurrentLocation()
    {
        string place = string.IsNullOrWhiteSpace(_country) ? _city : $"{_city}, {_country}";
        CurrentLocation.Text = $"Сейчас: {place}  ({_lat.ToString("0.00", CultureInfo.InvariantCulture)}, {_lon.ToString("0.00", CultureInfo.InvariantCulture)})";
    }

    // ───────────────────────── Навигация ─────────────────────────

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        string tag = (Nav.SelectedItem as ListBoxItem)?.Tag as string ?? "Weather";
        WeatherPage.Visibility = tag == "Weather" ? Visibility.Visible : Visibility.Collapsed;
        LookPage.Visibility = tag == "Look" ? Visibility.Visible : Visibility.Collapsed;
        IslandPage.Visibility = tag == "Island" ? Visibility.Visible : Visibility.Collapsed;
        DockPage.Visibility = tag == "Dock" ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
        ContentScroll.ScrollToTop();
    }

    private void OnTitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    // ───────────────────────── Поиск города ─────────────────────────

    private void OnCityTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSearch) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private async void OnCityKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _searchDebounce.Stop();
        await SearchCityAsync();
    }

    private async void OnCitySearch(object sender, RoutedEventArgs e)
    {
        _searchDebounce.Stop();
        await SearchCityAsync();
    }

    private async Task SearchCityAsync()
    {
        string q = CitySearch.Text.Trim();
        if (q.Length < 2)
        {
            CityResults.ItemsSource = null;
            CityStatus.Visibility = Visibility.Collapsed;
            return;
        }

        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        string code = (CountryBox.SelectedItem as CountryItem)?.Code ?? "";

        CityStatus.Text = "Ищу…";
        CityStatus.Visibility = Visibility.Visible;

        try
        {
            // Геокодер Open-Meteo: бесплатно, без ключа, умеет русский язык и фильтр по стране
            string url = "https://geocoding-api.open-meteo.com/v1/search" +
                         $"?name={Uri.EscapeDataString(q)}&count=15&language=ru&format=json" +
                         (code.Length == 2 ? $"&countryCode={code}" : "");
            string json = await Http.GetStringAsync(url, cts.Token);
            if (cts.IsCancellationRequested) return;

            var found = new List<CityItem>();
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.TryGetProperty("results", out var results))
                {
                    foreach (var r in results.EnumerateArray())
                    {
                        found.Add(new CityItem(
                            Str(r, "name"), Str(r, "admin1"), Str(r, "country"), Str(r, "country_code"),
                            r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble()));
                    }
                }
            }

            CityResults.DisplayMemberPath = nameof(CityItem.Display);
            CityResults.ItemsSource = found;
            CityStatus.Text = found.Count == 0 ? "Ничего не найдено. Попробуйте другое написание или выберите «Любая страна»." : "Выберите город из списка";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CityStatus.Text = "Не удалось выполнить поиск: " + ex.Message;
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private void OnCityPicked(object sender, SelectionChangedEventArgs e)
    {
        if (CityResults.SelectedItem is not CityItem c) return;
        _city = c.Name; _country = c.Country; _countryCode = c.CountryCode.ToUpperInvariant();
        _lat = c.Lat; _lon = c.Lon;
        UpdateCurrentLocation();
        CityStatus.Text = $"Выбрано: {c.Display}";

        _suppressSearch = true;
        CitySearch.Text = c.Name;
        _suppressSearch = false;
    }

    // ───────────────────────── Живой предпросмотр ─────────────────────────

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => PreviewAll();

    private void OnEqColorChanged(object sender, SelectionChangedEventArgs e) => PreviewAll();

    private void OnColorHexChanged(object sender, TextChangedEventArgs e)
    {
        UpdateColorPreviews();
        PreviewAll();
    }

    /// <summary>Показать текущие значения из окна на островке и доке, не сохраняя.</summary>
    private void PreviewAll()
    {
        if (!_ready) return;
        var glass = Theme.Parse(GlassHex.Text, Theme.DefaultGlass);
        var accent = Theme.Parse(AccentHex.Text, Theme.DefaultAccent);
        bool eqAccent = TagOf(EqColorBox, "Artwork") == "Accent";
        App.Island?.PreviewAppearance(OpacitySlider.Value, glass, accent, eqAccent);
        App.DockWin?.PreviewAppearance(OpacitySlider.Value, glass);
        ApplyAccentToThisWindow(accent);
    }

    // ── палитры ──

    private void BuildSwatches(WrapPanel panel, (string Name, string Hex)[] presets, TextBox target)
    {
        panel.Children.Clear();
        foreach (var (name, hex) in presets)
        {
            var color = Theme.Parse(hex, Colors.Gray);
            var swatch = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Margin = new Thickness(0, 0, 8, 6),
                Background = Theme.Brush(color),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = name,
                Tag = hex
            };
            swatch.MouseLeftButtonUp += (_, _) => target.Text = hex;
            panel.Children.Add(swatch);
        }
    }

    private void UpdateColorPreviews()
    {
        MarkSwatches(GlassSwatches, GlassHex, GlassPreview);
        MarkSwatches(AccentSwatches, AccentHex, AccentPreview);
    }

    private static void MarkSwatches(WrapPanel panel, TextBox box, Border preview)
    {
        bool ok = Theme.TryParse(box.Text, out var c);
        preview.Background = ok ? Theme.Brush(c) : Brushes.Transparent;
        box.BorderBrush = null;
        string hex = ok ? Theme.ToHex(c) : "";
        foreach (var child in panel.Children.OfType<Border>())
            child.BorderBrush = string.Equals(child.Tag as string, hex, StringComparison.OrdinalIgnoreCase)
                ? Brushes.White : Brushes.Transparent;
    }

    private void ApplyAccentToThisWindow(Color accent)
    {
        if (Resources["Accent"] is SolidColorBrush b && !b.IsFrozen) b.Color = accent;
    }

    private void OnResetColors(object sender, RoutedEventArgs e)
    {
        GlassHex.Text = Theme.ToHex(Theme.DefaultGlass);
        AccentHex.Text = Theme.ToHex(Theme.DefaultAccent);
        SelectByTag(EqColorBox, "Artwork", "Artwork");
    }

    // ───────────────────────── Сохранение ─────────────────────────

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // что требует перезапуска (окна создаются с этими параметрами)
        string layer = TagOf(LayerBox, "Smart");
        string trayMode = TagOf(TrayModeBox, "Own");
        string hideMode = TagOf(HideModeBox, "Smart");
        bool restart =
            _s.Blur != (BlurToggle.IsChecked == true) ||
            !string.Equals(_s.IslandLayer, layer, StringComparison.OrdinalIgnoreCase) ||
            _s.DockEnabled != (DockToggle.IsChecked == true) ||
            _s.DockHideTaskbar != (HideTaskbarToggle.IsChecked == true) ||
            Math.Abs(_s.DockIconSize - DockSizeSlider.Value) > 0.1 ||
            Math.Abs(_s.DockAppIconScale - IconScaleSlider.Value) > 0.005 ||
            Math.Abs(_s.DockBottomOffset - DockOffsetSlider.Value) > 0.1 ||
            !string.Equals(_s.DockHideMode, hideMode, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_s.DockTrayMode, trayMode, StringComparison.OrdinalIgnoreCase);

        bool locationChanged = _s.City != _city || Math.Abs(_s.Latitude - _lat) > 1e-6 || Math.Abs(_s.Longitude - _lon) > 1e-6;
        bool intervalChanged = _s.WeatherRefreshMinutes != (int)WeatherInterval.Value;

        _s.City = _city;
        _s.Country = _country;
        _s.CountryCode = (CountryBox.SelectedItem as CountryItem)?.Code is { Length: 2 } cc ? cc : _countryCode;
        _s.Latitude = _lat;
        _s.Longitude = _lon;
        _s.WeatherRefreshMinutes = (int)WeatherInterval.Value;

        _s.Opacity = Math.Round(OpacitySlider.Value, 2);
        _s.GlassColor = Theme.ToHex(Theme.Parse(GlassHex.Text, Theme.DefaultGlass));
        _s.AccentColor = Theme.ToHex(Theme.Parse(AccentHex.Text, Theme.DefaultAccent));
        _s.EqualizerColor = TagOf(EqColorBox, "Artwork");
        _s.Blur = BlurToggle.IsChecked == true;

        _s.IslandLayer = layer;
        _s.TopOffset = TopOffsetSlider.Value;
        _s.NotificationSeconds = (int)NotifySlider.Value;
        _s.HideInFullscreen = FullscreenToggle.IsChecked == true;

        _s.DockEnabled = DockToggle.IsChecked == true;
        _s.DockHideTaskbar = HideTaskbarToggle.IsChecked == true;
        _s.DockIconSize = DockSizeSlider.Value;
        _s.DockAppIconScale = Math.Round(IconScaleSlider.Value, 2);
        _s.DockBottomOffset = DockOffsetSlider.Value;
        _s.DockHideMode = hideMode;
        _s.DockTrayMode = trayMode;

        _s.Save();
        _saved = true;

        if (AutoStart.IsEnabled != (AutostartToggle.IsChecked == true))
            AutoStart.Set(AutostartToggle.IsChecked == true);

        if (restart)
        {
            Close();
            App.RestartApp();
            return;
        }

        // всё остальное применяем на лету
        App.Island?.ApplyLiveSettings();
        App.DockWin?.PreviewAppearance(_s.Opacity, Theme.Glass);
        if (intervalChanged) App.Weather.Restart();
        else if (locationChanged) _ = App.Weather.RefreshAsync();

        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close(); // откат — в обработчике Closed

    private void OnLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        OpenUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OnLinkButton(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string url) OpenUrl(url);
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OnOpenJson(object sender, RoutedEventArgs e)
    {
        _s.Save();
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppSettings.FilePath}\"") { UseShellExecute = true });
    }
}
