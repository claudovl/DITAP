using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DITAP.Controls;
using DITAP.Dock;
using DITAP.Interop;
using DITAP.Services;

namespace DITAP;

public enum IslandState { Idle, CompactMedia, Expanded, Notification }

/// <summary>Smart — прячется под окнами; Desktop — всегда под окнами; Topmost — всегда сверху.</summary>
public enum IslandLayer { Smart, Desktop, Topmost }

public partial class IslandWindow : Window
{
    // форма островка анимируется пружинами — отсюда «живой» отскок
    private readonly Spring _w = new(190), _h = new(36), _r = new(18) { Stiffness = 400, Damping = 34 };
    private readonly SpringAnimator _anim;

    private IntPtr _hwnd;
    private IslandState _state = IslandState.Idle;
    private bool _hover;

    private readonly IslandLayer _layer;
    private bool _hidden;   // спрятан: полноэкранное приложение или перекрыт окном
    private bool _peek;     // курсор подведён к спрятанному островку — показываем
    private DateTime _edgeSince = DateTime.MaxValue; // когда курсор упёрся в верхний край
    private int _layerTicks;

    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _layerTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _hoverOutTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _notifyTimer = new();

    private readonly Queue<NotificationItem> _notifyQueue = new();
    private NotificationItem? _currentNotification;

    private readonly AppSettings _settings = App.Settings;

    public IslandWindow()
    {
        InitializeComponent();

        _layer = Enum.TryParse<IslandLayer>(_settings.IslandLayer, true, out var l) ? l : IslandLayer.Smart;
        Topmost = _layer != IslandLayer.Desktop;
        _anim = new SpringAnimator(ApplyGeometry, _w, _h, _r);

        ApplyAppearance();
        if (_settings.Blur)
        {
            UpdateBlurBrush();
            WallpaperBackdrop.Changed += () => Dispatcher.InvokeAsync(UpdateBlurBrush);
        }
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => { PositionWindow(); ApplyGeometry(); UpdateClock(); };
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.PrimaryScreenWidth)) PositionWindow();
        };

        _clockTimer.Tick += (_, _) =>
        {
            UpdateClock();
            if (_state == IslandState.Expanded && !_hidden) UpdateProgress(); // прогресс виден только в развёрнутом виде
        };
        _clockTimer.Start();

        _layerTimer.Tick += (_, _) => UpdateLayering();
        _layerTimer.Start();

        _hoverOutTimer.Tick += (_, _) => { _hoverOutTimer.Stop(); _hover = false; UpdateState(); };

        _notifyTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, _settings.NotificationSeconds));
        _notifyTimer.Tick += (_, _) => { _notifyTimer.Stop(); NextNotification(); };

        App.Media.Changed += () => Dispatcher.InvokeAsync(UpdateMediaUi);
        App.Weather.Changed += () => Dispatcher.InvokeAsync(UpdateWeatherUi);
        App.Notifications.Received += n => Dispatcher.InvokeAsync(() => ShowNotification(n));
    }

    // ───────────────────────── Окно ─────────────────────────

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        int ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);


        if (_layer == IslandLayer.Desktop)
        {
            HwndSource.FromHwnd(_hwnd)?.AddHook(DesktopLayerHook);
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    // ── Размытие: кусок размытых обоев под стеклом (как Mica) ──
    private ImageBrush? _blurBrush;

    private void UpdateBlurBrush()
    {
        if (!_settings.Blur) return;
        _blurBrush = WallpaperBackdrop.CreateBrush();
        BlurLayer.Background = _blurBrush;
        BlurLayer.Visibility = _blurBrush != null ? Visibility.Visible : Visibility.Collapsed;
        // тень переезжает на непрозрачный слой обоев, иначе она просвечивает сквозь стекло
        Backplate.Effect = _blurBrush != null ? null : Backplate.Effect;
        ApplyGeometry();
    }

    /// <summary>Режим Desktop: при любой попытке поднять окно отправляем его в самый низ.</summary>
    private IntPtr DesktopLayerHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_WINDOWPOSCHANGING)
        {
            var wp = Marshal.PtrToStructure<NativeMethods.WINDOWPOS>(lParam);
            wp.hwndInsertAfter = NativeMethods.HWND_BOTTOM;
            wp.flags &= ~NativeMethods.SWP_NOZORDER;
            Marshal.StructureToPtr(wp, lParam, false);
        }
        return IntPtr.Zero;
    }

    private Color _accentColor = Theme.DefaultAccent;

    /// <summary>Предпросмотр оформления из окна настроек (прозрачность и цвета).</summary>
    public void PreviewAppearance(double opacity, Color glass, Color accent, bool eqFromAccent)
    {
        IslandFill.Color = Theme.GlassWithAlpha(glass, opacity);
        var text = Theme.TextFor(glass, opacity);
        Foreground = Theme.Brush(text);
        ProgressTrackBg.Background = Theme.Brush(text, 0x33);
        ProgressFill.Background = Theme.Brush(accent);
        NotifyBadge.Fill = Theme.Brush(accent);
        _accentColor = accent;
        _eqFromAccent = eqFromAccent;
        UpdateEqualizerColors();
    }

    private bool _eqFromAccent;

    private void UpdateEqualizerColors()
    {
        var brush = Theme.Brush(_eqFromAccent ? _accentColor : App.Media.State.Accent);
        CompactEq.BarBrush = brush;
        ExpandedEq.BarBrush = brush;
    }

    /// <summary>Применить настройки, которые не требуют перезапуска.</summary>
    public void ApplyLiveSettings()
    {
        ApplyAppearance();
        PositionWindow();
        ApplyGeometry();
        _notifyTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, _settings.NotificationSeconds));
    }

    private void ApplyAppearance() =>
        PreviewAppearance(_settings.Opacity, Theme.Glass, Theme.Accent,
            string.Equals(_settings.EqualizerColor, "Accent", StringComparison.OrdinalIgnoreCase));

    private void PositionWindow()
    {
        Left = SystemParameters.PrimaryScreenWidth / 2 - Width / 2;
        Top = _settings.TopOffset;
    }

    /// <summary>Каждые 300 мс: прятать ли островок (полный экран, перекрытие окном) и держать слой.</summary>
    private void UpdateLayering()
    {
        if (_hwnd == IntPtr.Zero) return;

        bool fullscreen = _settings.HideInFullscreen && NativeMethods.IsForegroundFullscreen(_hwnd);
        bool overlapped = false;
        var rect = IslandScreenRect(4);

        // курсор у верхнего края над островком → показать («подсмотреть»)
        NativeMethods.GetCursorPos(out var pt);
        var mon = NativeMethods.MonitorOf(_hwnd).rcMonitor;
        bool inZone = pt.X >= rect.Left - 40 && pt.X <= rect.Right + 40 && pt.Y >= mon.Top && pt.Y <= rect.Bottom;
        bool atEdge = inZone && pt.Y <= mon.Top + 2;
        if (atEdge) { if (_edgeSince == DateTime.MaxValue) _edgeSince = DateTime.Now; }
        else _edgeSince = DateTime.MaxValue;

        if (_hidden)
        {
            // спрятан: показываемся, когда курсор упёрся в край над островком
            // (в полноэкранных приложениях — с небольшой задержкой, чтобы не мешать в играх)
            double dwell = fullscreen ? 0.35 : 0;
            if (atEdge && (DateTime.Now - _edgeSince).TotalSeconds >= dwell) _peek = true;
        }
        else if (!inZone && !_hover) _peek = false;

        if (_layer == IslandLayer.Smart && !fullscreen) overlapped = IsOverlappedByWindow(rect);

        bool hide = (fullscreen || overlapped) && !_peek && !_hover && _currentNotification == null;
        SetHidden(hide);

        if (!hide && _peek && fullscreen)
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        else if (!hide && _layer != IslandLayer.Desktop && ++_layerTicks % 7 == 0)
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private NativeMethods.RECT IslandScreenRect(int marginPx)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double x = Left + (Width - _w.Target) / 2;
        return new NativeMethods.RECT
        {
            Left = (int)(x * dpi.DpiScaleX) - marginPx,
            Top = (int)(Top * dpi.DpiScaleY) - marginPx,
            Right = (int)((x + _w.Target) * dpi.DpiScaleX) + marginPx,
            Bottom = (int)((Top + _h.Target) * dpi.DpiScaleY) + marginPx
        };
    }

    private static bool IsOverlappedByWindow(NativeMethods.RECT island)
    {
        try
        {
            foreach (var w in WindowEnumerator.GetAppWindowsCached())
            {
                if (w.IsMinimized) continue;
                if (NativeMethods.Intersects(NativeMethods.FrameRect(w.Handle), island)) return true;
            }
        }
        catch { }
        return false;
    }

    private void SetHidden(bool hide)
    {
        if (hide == _hidden) return;
        _hidden = hide;
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(hide ? 0 : 1, TimeSpan.FromMilliseconds(hide ? 180 : 220)));
        Root.IsHitTestVisible = !hide; // прозрачные пиксели пропускают клики к окну под островком
        UpdateEqualizers();
    }

    /// <summary>Анимируем только видимый эквалайзер: скрытый и спрятанный островок не перерисовываются.</summary>
    private void UpdateEqualizers()
    {
        bool playing = App.Media.State.IsPlaying && !_hidden;
        CompactEq.IsPlaying = playing && _state == IslandState.CompactMedia;
        ExpandedEq.IsPlaying = playing && _state == IslandState.Expanded;
    }

    // ───────────────────────── Состояния ─────────────────────────

    private IslandState ComputeState()
    {
        if (_currentNotification != null) return IslandState.Notification;
        if (_hover) return IslandState.Expanded;
        if (App.Media.State is { HasSession: true, IsPlaying: true }) return IslandState.CompactMedia;
        return IslandState.Idle;
    }

    private void UpdateState(bool force = false)
    {
        var next = ComputeState();
        if (next == _state && !force)
        {
            // размер развёрнутого вида может меняться (появилась/пропала музыка)
            if (next == IslandState.Expanded) SetTargets(next);
            return;
        }

        _state = next;
        SetTargets(next);

        UpdateEqualizers();
        if (next == IslandState.Expanded) UpdateProgress();

        ShowView(IdleView, next == IslandState.Idle);
        ShowView(CompactView, next == IslandState.CompactMedia);
        ShowView(ExpandedView, next == IslandState.Expanded);
        ShowView(NotifyView, next == IslandState.Notification);
    }

    private void SetTargets(IslandState s)
    {
        (double w, double h, double r) = s switch
        {
            IslandState.CompactMedia => (300.0, 36.0, 18.0),
            IslandState.Expanded => (440.0, MeasureExpandedHeight(), 34.0),
            IslandState.Notification => (400.0, 78.0, 32.0),
            _ => (190.0, 36.0, 18.0)
        };
        _w.Target = w; _h.Target = h; _r.Target = r;
        _anim.Start();
    }

    private double MeasureExpandedHeight()
    {
        ExpandedView.Measure(new Size(440, double.PositiveInfinity));
        return Math.Ceiling(ExpandedView.DesiredSize.Height);
    }

    private static void ShowView(FrameworkElement view, bool visible)
    {
        view.IsHitTestVisible = visible;
        var anim = new DoubleAnimation(visible ? 1 : 0, TimeSpan.FromMilliseconds(visible ? 220 : 120))
        {
            BeginTime = TimeSpan.FromMilliseconds(visible ? 70 : 0),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        view.BeginAnimation(OpacityProperty, anim);
    }

    private void ApplyGeometry()
    {
        double w = Math.Max(20, _w.Value), h = Math.Max(20, _h.Value);
        double r = Math.Min(_r.Value, h / 2);
        double x = (Width - w) / 2;

        foreach (FrameworkElement el in new FrameworkElement[] { BlurLayer, Backplate, ContentHost })
        {
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, 0);
            el.Width = w;
            el.Height = h;
        }
        Backplate.CornerRadius = new CornerRadius(r);
        BlurLayer.CornerRadius = new CornerRadius(r);
        if (_blurBrush != null && !double.IsNaN(Left))
            _blurBrush.Viewbox = new Rect(Left + x, Top, w, h); // кусок обоев прямо под островком
        ContentHost.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }

    // ───────────────────────── Мышь ─────────────────────────

    private void OnIslandMouseEnter(object sender, MouseEventArgs e)
    {
        _hoverOutTimer.Stop();
        if (_state == IslandState.Notification) { _notifyTimer.Stop(); return; } // читаем — не закрываем
        _hover = true;
        UpdateState();
    }

    private void OnIslandMouseLeave(object sender, MouseEventArgs e)
    {
        if (_state == IslandState.Notification) { _notifyTimer.Start(); return; }
        _hoverOutTimer.Start();
    }

    private void OnIslandRightClick(object sender, MouseButtonEventArgs e) => App.ShowAppMenu();

    private async void OnPlayPause(object sender, RoutedEventArgs e) => await App.Media.PlayPauseAsync();
    private async void OnNext(object sender, RoutedEventArgs e) => await App.Media.NextAsync();
    private async void OnPrevious(object sender, RoutedEventArgs e) => await App.Media.PreviousAsync();

    private void OnNotificationClick(object sender, MouseButtonEventArgs e)
    {
        _notifyTimer.Stop();
        NextNotification();
    }

    // ───────────────────────── Уведомления ─────────────────────────

    /// <summary>Публичный вход: так любой модуль может показать что-то на островке.</summary>
    public void ShowNotification(string app, string title, string body) =>
        ShowNotification(new NotificationItem(app, title, body));

    public void ShowNotification(NotificationItem item)
    {
        _notifyQueue.Enqueue(item);
        if (_currentNotification == null) NextNotification();
    }

    private void NextNotification()
    {
        if (_notifyQueue.Count == 0)
        {
            _currentNotification = null;
            UpdateState();
            return;
        }

        _currentNotification = _notifyQueue.Dequeue();
        NotifyApp.Text = string.IsNullOrEmpty(_currentNotification.AppName) ? "Уведомление" : _currentNotification.AppName;
        NotifyTitle.Text = _currentNotification.Title;
        NotifyBody.Text = _currentNotification.Body;
        NotifyBody.Visibility = string.IsNullOrEmpty(_currentNotification.Body) ? Visibility.Collapsed : Visibility.Visible;

        _hover = false;
        UpdateState(force: true);
        UpdateLayering(); // если островок был спрятан под окном — показать сразу
        _notifyTimer.Start();
    }

    // ───────────────────────── Данные → UI ─────────────────────────

    private void UpdateClock()
    {
        var now = DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
        if (IdleClock.Text == now) return; // текст меняется раз в минуту — не трогаем разметку зря
        IdleClock.Text = now;
        HdrClock.Text = now;
    }

    private void UpdateMediaUi()
    {
        var m = App.Media.State;

        MediaPanel.Visibility = m.HasSession ? Visibility.Visible : Visibility.Collapsed;
        NoMediaPanel.Visibility = m.HasSession ? Visibility.Collapsed : Visibility.Visible;

        CompactTitle.Text = string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} — {m.Artist}";
        ExpTitle.Text = string.IsNullOrEmpty(m.Title) ? "Без названия" : m.Title;
        ExpArtist.Text = m.Artist;
        ExpApp.Text = m.AppName;

        if (m.Artwork != null)
        {
            var brush = new ImageBrush(m.Artwork) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            CompactArt.Background = brush;
            ExpandedArt.Background = brush;
            ExpandedArtGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            CompactArt.Background = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255));
            ExpandedArt.ClearValue(Border.BackgroundProperty);
            ExpandedArt.Background = new LinearGradientBrush(Color.FromRgb(0x3A, 0x3A, 0x46), Color.FromRgb(0x1C, 0x1C, 0x22), 45);
            ExpandedArtGlyph.Visibility = Visibility.Visible;
        }

        UpdateEqualizerColors();
        UpdateEqualizers();

        PlayButton.Content = m.IsPlaying ? "" : "";
        PlayButton.ToolTip = m.IsPlaying ? "Пауза" : "Воспроизвести";

        UpdateProgress();
        UpdateState();
    }

    private void UpdateProgress()
    {
        var m = App.Media.State;
        if (!m.HasSession || m.Duration <= TimeSpan.Zero)
        {
            ProgressFill.Width = 0;
            PosText.Text = DurText.Text = "";
            return;
        }
        var pos = m.EstimatedPosition;
        double ratio = Math.Clamp(pos.TotalSeconds / m.Duration.TotalSeconds, 0, 1);
        ProgressFill.Width = ProgressTrack.ActualWidth * ratio;
        PosText.Text = FormatTime(pos);
        DurText.Text = "−" + FormatTime(m.Duration - pos);
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private void UpdateWeatherUi()
    {
        var w = App.Weather.Current;
        if (w == null) return;

        IdleWeatherIcon.Text = HdrWeatherIcon.Text = BigWeatherIcon.Text = w.Icon;
        IdleTemp.Text = w.TempText;
        HdrWeatherText.Text = $"{w.City} · {w.TempText} · {w.Description}";
        BigTemp.Text = w.TempText;
        BigDesc.Text = $"{w.Description}, ощущается как {WeatherService.FormatTemp(w.FeelsLike)} · ветер {Math.Round(w.WindSpeed)} м/с";

        if (_state == IslandState.Expanded) SetTargets(_state);
    }
}
