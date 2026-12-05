using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DITAP.Controls;
using DITAP.Services;
using static DITAP.Interop.NativeMethods;

namespace DITAP.Dock;

/// <summary>
/// Док вместо панели задач: плавает над нижним краем, ширина подстраивается под количество значков.
/// Слева — «Пуск», дальше закреплённые и запущенные приложения, справа — трей, раскладка, быстрые настройки и часы.
/// </summary>
public partial class DockWindow : Window
{
    private sealed record PinInfo(string ExeKey, string Name, ImageSource? Icon);

    private readonly AppSettings _s = App.Settings;
    private readonly double _icon;
    private readonly double _pad = 7;
    private readonly double _dockH;
    private readonly double _offset;
    private const double RoomAbove = 90; // место под увеличение значков и подпись

    private readonly Spring _w = new(200);
    private readonly SpringAnimator _anim;

    private readonly StackPanel _apps = new() { Orientation = Orientation.Horizontal };
    private readonly Dictionary<string, DockSlot> _slots = new();
    private readonly Dictionary<string, PinInfo> _pinCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _runOrder = new();
    private List<string> _currentKeys = new();

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _topTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private readonly TextBlock _time = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _date = new() { FontSize = 11, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _layout = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private IntPtr _hwnd;
    private readonly AppBar _appBar = new();

    // ── автоскрытие ──
    private enum HideMode { Smart, Always, Never }
    private readonly HideMode _hideMode;
    private readonly TranslateTransform _slide = new();
    private readonly DispatcherTimer _autoHideTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _autoHidden;
    private bool _menuOpen;
    private bool _overlapCached;
    private int _autoHideTicks;
    private DateTime _revealUntil = DateTime.MinValue;
    private DateTime _edgeSince = DateTime.MaxValue;
    private bool _fullscreenCached;
    private bool _hiddenForFullscreen;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private int _lastLangId;

    public DockWindow()
    {
        InitializeComponent();

        _icon = Math.Clamp(_s.DockIconSize, 28, 80);
        _dockH = _icon + _pad * 2;
        _offset = Math.Max(0, _s.DockBottomOffset);
        _anim = new SpringAnimator(ApplyGeometry, _w);
        _hideMode = Enum.TryParse<HideMode>(_s.DockHideMode, true, out var hm) ? hm : HideMode.Smart;
        Root.RenderTransform = _slide;

        ItemsRow.Height = _dockH;

        if (_s.Blur)
        {
            UpdateBlurBrush();
            WallpaperBackdrop.Changed += () => Dispatcher.InvokeAsync(UpdateBlurBrush);
        }

        ImportPinnedOnFirstRun();
        BuildFixedItems();
        PreviewAppearance(_s.Opacity, Theme.Glass);

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            PositionWindow();
            Refresh();
            _w.Snap();
            ApplyGeometry();
        };
        Closed += (_, _) => ReleaseAppBar();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            PositionWindow();
            ReserveSpace();
        });

        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();
        _clockTimer.Tick += (_, _) => UpdateClockAndLayout();
        _clockTimer.Start();
        _topTimer.Tick += (_, _) => KeepOnTop();
        _topTimer.Start();
        if (_hideMode != HideMode.Never)
        {
            _autoHideTimer.Tick += (_, _) => UpdateAutoHide();
            _autoHideTimer.Start();
        }
        UpdateClockAndLayout();
    }

    private ImageBrush? _blurBrush;

    private void UpdateBlurBrush()
    {
        _blurBrush = WallpaperBackdrop.CreateBrush();
        BlurLayer.Background = _blurBrush;
        BlurLayer.Visibility = _blurBrush != null ? Visibility.Visible : Visibility.Collapsed;
        if (_blurBrush != null) Backplate.Effect = null; // тень — у непрозрачного слоя обоев
        ApplyGeometry();
    }

    private Brush _textBrush = Brushes.White;
    private readonly List<Border> _separators = new();

    /// <summary>Предпросмотр оформления из окна настроек (прозрачность и цвет стекла).</summary>
    public void PreviewAppearance(double opacity, Color glass)
    {
        DockFill.Color = Theme.GlassWithAlpha(glass, opacity);
        var text = Theme.TextFor(glass, opacity);
        _textBrush = Theme.Brush(text);
        Foreground = _textBrush;
        foreach (var sep in _separators) sep.Background = Theme.Brush(text, 0x38);
        foreach (var slot in _slots.Values) slot.SetDotBrush(_textBrush);
    }

    // ───────────────────────── Окно ─────────────────────────

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        if (ReservesSpace)
        {
            _appBar.Register(_hwnd);
            ReserveSpace();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_appBar.CallbackMessage != 0 && msg == (int)_appBar.CallbackMessage)
        {
            if (wParam.ToInt32() == ABN_POSCHANGED) _appBar.Refresh();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Место под док резервируется только когда он не прячется.</summary>
    private bool ReservesSpace => _hideMode == HideMode.Never && _s.DockReserveSpace;

    private void ReserveSpace()
    {
        if (!ReservesSpace || _hwnd == IntPtr.Zero) return;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        _appBar.Reserve((int)Math.Ceiling((_dockH + _offset + 4) * scale));
    }

    public void ReleaseAppBar() => _appBar.Unregister();

    private void PositionWindow()
    {
        Width = SystemParameters.PrimaryScreenWidth;
        Height = _dockH + _offset + RoomAbove;
        Left = 0;
        Top = SystemParameters.PrimaryScreenHeight - Height;
        ApplyGeometry();
    }

    private void KeepOnTop()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool fullscreen = NativeFullscreen();
        if (_hideMode != HideMode.Never)
        {
            // при автоскрытии полный экран обрабатывает UpdateAutoHide (чтобы док выезжал у края)
            if (!fullscreen) SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }
        if (fullscreen != _hiddenForFullscreen)
        {
            _hiddenForFullscreen = fullscreen;
            Root.BeginAnimation(OpacityProperty, new DoubleAnimation(fullscreen ? 0 : 1, TimeSpan.FromMilliseconds(200)));
            Root.IsHitTestVisible = !fullscreen;
        }
        if (!fullscreen)
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    // ───────────────────────── Автоскрытие ─────────────────────────

    /// <summary>
    /// Каждые 100 мс: курсор у нижнего края → показать док; ушёл → спрятать,
    /// если док мешает окну (Smart) или всегда (Always).
    /// </summary>
    private void UpdateAutoHide()
    {
        if (_hwnd == IntPtr.Zero) return;

        var dock = DockScreenRect();
        var mon = MonitorOf(_hwnd).rcMonitor;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        GetCursorPos(out var pt);

        bool atEdge = pt.Y >= mon.Bottom - 3 && pt.X >= dock.Left - 80 && pt.X <= dock.Right + 80;
        if (atEdge) { if (_edgeSince == DateTime.MaxValue) _edgeSince = DateTime.Now; }
        else _edgeSince = DateTime.MaxValue;
        // в полноэкранных приложениях (игры, видео) — небольшая задержка у края
        if (atEdge && _fullscreenCached && (DateTime.Now - _edgeSince).TotalSeconds < 0.35) atEdge = false;
        bool overDock = pt.X >= dock.Left - 24 && pt.X <= dock.Right + 24 &&
                        pt.Y >= dock.Top - (int)(RoomAbove * scale * 0.6) && pt.Y <= mon.Bottom;
        bool busy = _trayFlyout != null || _menuOpen;

        if (atEdge || busy || (!_autoHidden && overDock))
            _revealUntil = DateTime.Now.AddMilliseconds(450); // небольшая задержка перед уходом вниз

        // перекрытие окнами считаем реже — это дороже
        if (_autoHideTicks++ % 3 == 0)
        {
            _fullscreenCached = NativeFullscreen();
            if (_hideMode == HideMode.Smart) _overlapCached = IsDockOverlapped(dock);
        }

        bool reveal = DateTime.Now < _revealUntil;
        bool hide = !reveal && (_hideMode == HideMode.Always || _overlapCached || _fullscreenCached);
        bool wasHidden = _autoHidden;
        SetAutoHidden(hide);

        // выезжаем поверх полноэкранного окна — поднять док наверх
        if (wasHidden && !hide)
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private RECT DockScreenRect()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double w = Math.Max(40, _w.Target);
        double x = Left + (Width - w) / 2;
        double y = Top + Height - _offset - _dockH;
        return new RECT
        {
            Left = (int)(x * dpi.DpiScaleX),
            Top = (int)(y * dpi.DpiScaleY),
            Right = (int)((x + w) * dpi.DpiScaleX),
            Bottom = (int)((y + _dockH) * dpi.DpiScaleY)
        };
    }

    private static bool IsDockOverlapped(RECT dock)
    {
        try
        {
            foreach (var w in WindowEnumerator.GetAppWindowsCached())
            {
                if (w.IsMinimized) continue;
                if (Intersects(FrameRect(w.Handle), dock)) return true;
            }
        }
        catch { }
        return false;
    }

    private void SetAutoHidden(bool hide)
    {
        if (hide == _autoHidden) return;
        _autoHidden = hide;
        if (hide) HideLabel();

        var anim = new DoubleAnimation(hide ? _dockH + _offset + 16 : 0, TimeSpan.FromMilliseconds(hide ? 240 : 300))
        {
            EasingFunction = hide ? new CubicEase { EasingMode = EasingMode.EaseIn }
                                  : new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut }
        };
        _slide.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private bool NativeFullscreen() => _s.HideInFullscreen && IsForegroundFullscreen(_hwnd);

    // ───────────────────────── Геометрия ─────────────────────────

    private void Remeasure()
    {
        ItemsRow.Measure(new Size(double.PositiveInfinity, _dockH));
        _w.Target = ItemsRow.DesiredSize.Width + _pad * 2;
        _anim.Start();
    }

    private void ApplyGeometry()
    {
        if (Width <= 0 || double.IsNaN(Width)) return;
        double y = Height - _offset - _dockH;
        double w = Math.Max(40, _w.Value);

        var radius = new CornerRadius(Math.Min(_dockH / 2, _dockH * 0.36));
        foreach (var b in new[] { BlurLayer, Backplate })
        {
            Canvas.SetLeft(b, (Width - w) / 2);
            Canvas.SetTop(b, y);
            b.Width = w;
            b.Height = _dockH;
            b.CornerRadius = radius;
        }
        if (_blurBrush != null) _blurBrush.Viewbox = new Rect(Left + (Width - w) / 2, Top + y, w, _dockH);

        double rowW = ItemsRow.DesiredSize.Width;
        Canvas.SetLeft(ItemsRow, (Width - rowW) / 2);
        Canvas.SetTop(ItemsRow, y);
    }

    // ───────────────────────── Постоянные элементы ─────────────────────────

    private void BuildFixedItems()
    {
        // «Пуск»: логотип из четырёх квадратов
        var start = new DockCell(_icon + 10, _dockH, _icon * 0.62) { Caption = "Пуск" };
        var logo = new UniformGrid { Rows = 2, Columns = 2 };
        var blue = new LinearGradientBrush(Color.FromRgb(0x7C, 0xC4, 0xFF), Color.FromRgb(0x2F, 0x8C, 0xF0), 90);
        blue.Freeze();
        for (int i = 0; i < 4; i++)
            logo.Children.Add(new Rectangle { Fill = blue, Margin = new Thickness(1.2), RadiusX = 1.5, RadiusY = 1.5 });
        start.Children.Clear();
        start.Children.Add(logo); // логотип без трансформаций — ниже вешаем hover на сам logo
        logo.Width = logo.Height = _icon * 0.56;
        logo.RenderTransformOrigin = new Point(0.5, 0.5);
        var logoScale = new ScaleTransform(1, 1);
        logo.RenderTransform = logoScale;
        start.MouseEnter += (_, _) => { AnimateScale(logoScale, 1.12); ShowLabel(start); };
        start.MouseLeave += (_, _) => { AnimateScale(logoScale, 1.0); HideLabel(); };
        start.MouseLeftButtonUp += (_, _) => PressWin();
        start.MouseRightButtonUp += (_, e) => { App.ShowAppMenu(); e.Handled = true; };
        ItemsRow.Children.Add(start);

        ItemsRow.Children.Add(_apps);
        ItemsRow.Children.Add(MakeSeparator());

        // Трей: окно со скрытыми значками
        ItemsRow.Children.Add(MakeGlyphCell("", "Значки в трее", 32, OpenTray));

        // Раскладка клавиатуры
        var lang = new DockCell(34, _dockH, 30) { Caption = "Раскладка (Win+Пробел)" };
        lang.Children.Add(_layout);
        WireSimple(lang, () => PressWin(VK_SPACE));
        ItemsRow.Children.Add(lang);

        // Шестерёнка: системное окно «сеть, звук, Bluetooth, яркость…» (Win+A)
        ItemsRow.Children.Add(MakeGlyphCell("", "Сеть, звук и быстрые настройки", 36, () => PressWin((byte)'A')));

        // Часы → уведомления и календарь (Win+N)
        var clock = new DockCell(70, _dockH, 30) { Caption = "Уведомления и календарь" };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_time);
        stack.Children.Add(_date);
        clock.Children.Add(stack);
        WireSimple(clock, () => PressWin((byte)'N'));
        ItemsRow.Children.Add(clock);
    }

    private TrayFlyout? _trayFlyout;

    private void OpenTray()
    {
        var area = App.Shell?.NotificationArea;
        if (area == null) { App.Taskbar.OpenTrayOverflow(); return; } // запасной вариант

        if (_trayFlyout != null) { _trayFlyout.Close(); return; } // повторный клик — закрыть

        HideLabel();
        var cell = ItemsRow.Children.OfType<DockCell>().First(c => c.Caption == "Значки в трее");
        var p = cell.TranslatePoint(new Point(cell.ActualWidth / 2, 0), Root);
        var anchor = new Point(Left + p.X, Top + Canvas.GetTop(Backplate) - 6);

        _trayFlyout = new TrayFlyout(area, anchor);
        _trayFlyout.Closed += (_, _) => _trayFlyout = null;
        _trayFlyout.Show();
    }

    private DockCell MakeGlyphCell(string glyph, string caption, double width, Action click)
    {
        var cell = new DockCell(width, _dockH, 26) { Caption = caption };
        cell.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        WireSimple(cell, click);
        return cell;
    }

    private void WireSimple(DockCell cell, Action click)
    {
        cell.MouseEnter += (_, _) =>
        {
            ShowLabel(cell);
            cell.Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255));
        };
        cell.MouseLeave += (_, _) => { HideLabel(); cell.Background = Brushes.Transparent; };
        cell.MouseLeftButtonUp += (_, _) => click();
    }

    private Border MakeSeparator()
    {
        var sep = new Border
        {
            Width = 1,
            Height = _dockH * 0.55,
            Margin = new Thickness(6, 0, 6, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };
        _separators.Add(sep);
        return sep;
    }

    private static void AnimateScale(ScaleTransform st, double to)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    private void UpdateClockAndLayout()
    {
        var now = DateTime.Now;
        string t = now.ToString("HH:mm", Ru);
        if (_time.Text != t)
        {
            _time.Text = t;
            _date.Text = now.ToString("ddd, d MMM", Ru).TrimEnd('.');
        }

        try
        {
            var fg = GetForegroundWindow();
            uint thread = GetWindowThreadProcessId(fg, out _);
            int langId = (int)((long)GetKeyboardLayout(thread) & 0xFFFF);
            if (langId != 0 && langId != _lastLangId)
            {
                _lastLangId = langId;
                _layout.Text = CultureInfo.GetCultureInfo(langId).TwoLetterISOLanguageName.ToUpperInvariant();
            }
        }
        catch { /* неизвестный язык — оставляем прошлое значение */ }
    }

    // ───────────────────────── Подпись ─────────────────────────

    private void ShowLabel(DockCell cell)
    {
        if (string.IsNullOrEmpty(cell.Caption)) return;
        LabelText.Text = cell.Caption;
        HoverLabel.Visibility = Visibility.Visible;
        HoverLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var p = cell.TranslatePoint(new Point(cell.ActualWidth / 2, 0), Root);
        Canvas.SetLeft(HoverLabel, Math.Clamp(p.X - HoverLabel.DesiredSize.Width / 2, 4, Width - HoverLabel.DesiredSize.Width - 4));
        Canvas.SetTop(HoverLabel, Height - _offset - _dockH - HoverLabel.DesiredSize.Height - _icon * 0.3 - 8);
        HoverLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
    }

    private void HideLabel() => HoverLabel.Visibility = Visibility.Collapsed;

    // ───────────────────────── Приложения ─────────────────────────

    private void ImportPinnedOnFirstRun()
    {
        if (_s.DockPinned != null) return;
        var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        _s.DockPinned = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.lnk").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        _s.Save();
    }

    private PinInfo GetPinInfo(string path)
    {
        if (_pinCache.TryGetValue(path, out var info)) return info;

        string exe = path;
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            exe = AppIcons.ResolveShortcut(path)?.Target ?? "";

        string name = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? System.IO.Path.GetFileNameWithoutExtension(path)
            : AppIcons.AppName(path);

        info = new PinInfo(exe.ToLowerInvariant(), name, AppIcons.ForFile(path));
        _pinCache[path] = info;
        return info;
    }

    private void Refresh()
    {
        List<AppWindow> windows;
        try { windows = WindowEnumerator.GetAppWindowsCached(); }
        catch { return; }

        var items = new List<DockItem>();
        var byExe = new Dictionary<string, DockItem>();

        var seenPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _s.DockPinned ?? new List<string>())
        {
            if (!seenPins.Add(p)) continue;
            var info = GetPinInfo(p);
            var item = new DockItem
            {
                Key = "pin:" + p.ToLowerInvariant(),
                LaunchPath = p,
                ExeKey = info.ExeKey,
                Name = info.Name,
                Pinned = true,
                Icon = info.Icon
            };
            items.Add(item);
            if (item.ExeKey.Length > 0 && !byExe.ContainsKey(item.ExeKey)) byExe[item.ExeKey] = item;
        }

        var running = new List<DockItem>();
        foreach (var w in windows)
        {
            string key = w.ExePath.Length > 0 ? w.ExePath.ToLowerInvariant() : "hwnd:" + w.Handle;
            if (!byExe.TryGetValue(key, out var item))
            {
                item = new DockItem
                {
                    Key = "run:" + key,
                    LaunchPath = w.ExePath.Length > 0 ? w.ExePath : null,
                    ExeKey = key,
                    Name = w.ExePath.Length > 0 ? AppIcons.AppName(w.ExePath) : w.Title,
                    Icon = AppIcons.ForFile(w.ExePath) ?? AppIcons.ForWindow(w.Handle, key)
                };
                byExe[key] = item;
                running.Add(item);
            }
            item.Windows.Add(w);
        }

        // незакреплённые — в порядке первого появления, чтобы значки не прыгали
        foreach (var r in running)
            if (!_runOrder.Contains(r.Key)) _runOrder.Add(r.Key);
        _runOrder.RemoveAll(k => running.All(r => r.Key != k));
        items.AddRange(running.OrderBy(r => _runOrder.IndexOf(r.Key)));

        // перестраиваем ряд, только если поменялся состав
        var keys = items.Select(i => i.Key).ToList();
        if (!keys.SequenceEqual(_currentKeys))
        {
            _apps.Children.Clear();
            foreach (var item in items)
            {
                if (!_slots.TryGetValue(item.Key, out var slot))
                {
                    slot = CreateSlot(item);
                    _slots[item.Key] = slot;
                    if (_currentKeys.Count > 0) slot.AppearAnimated();
                }
                _apps.Children.Add(slot);
            }
            foreach (var stale in _slots.Keys.Except(keys).ToList()) _slots.Remove(stale);
            _currentKeys = keys;
            Remeasure();
        }

        var fg = GetForegroundWindow();
        foreach (var item in items)
            _slots[item.Key].Update(item, item.Windows.Any(w => w.Handle == fg));
    }

    private DockSlot CreateSlot(DockItem item)
    {
        var slot = new DockSlot(item, _icon, _icon * Math.Clamp(_s.DockAppIconScale, 0.5, 1.0), _dockH);
        slot.SetDotBrush(_textBrush);
        slot.MouseEnter += (_, _) => { slot.SetHover(true); ShowLabel(slot); };
        slot.MouseLeave += (_, _) => { slot.SetHover(false); HideLabel(); };
        slot.MouseLeftButtonUp += (_, _) => OnSlotClick(slot);
        slot.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle) { Launch(slot.Item); slot.Bounce(); }
        };
        slot.MouseRightButtonUp += (_, e) => { ShowSlotMenu(slot); e.Handled = true; };
        return slot;
    }

    private void OnSlotClick(DockSlot slot)
    {
        var item = slot.Item;
        if (item.Windows.Count == 0)
        {
            Launch(item);
            slot.Bounce();
            return;
        }

        var fg = GetForegroundWindow();
        var ordered = item.Windows.OrderBy(w => w.Handle.ToInt64()).ToList(); // стабильный порядок для перебора
        int idx = ordered.FindIndex(w => w.Handle == fg);

        if (idx >= 0)
        {
            if (ordered.Count == 1) ShowWindow(fg, SW_MINIMIZE);              // активно → свернуть
            else ActivateWindow(ordered[(idx + 1) % ordered.Count].Handle);          // несколько окон → следующее
        }
        else
        {
            ActivateWindow(item.Windows[0].Handle); // самое недавнее окно приложения
        }
    }

    private static void Launch(DockItem item)
    {
        if (string.IsNullOrEmpty(item.LaunchPath)) return;
        try { Process.Start(new ProcessStartInfo(item.LaunchPath) { UseShellExecute = true }); }
        catch { /* например, UWP-приложение нельзя запустить по пути exe */ }
    }

    private void ShowSlotMenu(DockSlot slot)
    {
        var item = slot.Item;
        var menu = new ContextMenu();

        foreach (var w in item.Windows)
        {
            var h = w.Handle;
            var mi = new MenuItem { Header = w.Title.Length > 60 ? w.Title[..57] + "…" : w.Title };
            mi.Click += (_, _) => ActivateWindow(h);
            menu.Items.Add(mi);
        }
        if (item.Windows.Count > 0) menu.Items.Add(new Separator());

        var open = new MenuItem { Header = item.Windows.Count > 0 ? "Открыть новое окно" : "Открыть", IsEnabled = item.LaunchPath != null };
        open.Click += (_, _) => { Launch(item); slot.Bounce(); };
        menu.Items.Add(open);

        if (item.LaunchPath != null)
        {
            var pin = new MenuItem { Header = item.Pinned ? "Открепить от дока" : "Закрепить в доке" };
            pin.Click += (_, _) => TogglePin(item);
            menu.Items.Add(pin);
        }

        if (item.Windows.Count > 0)
        {
            var close = new MenuItem { Header = item.Windows.Count == 1 ? "Закрыть окно" : $"Закрыть все окна ({item.Windows.Count})" };
            close.Click += (_, _) =>
            {
                foreach (var w in item.Windows) PostMessage(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            };
            menu.Items.Add(close);
        }

        HideLabel();
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => _menuOpen = false;
        menu.PlacementTarget = slot;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private void TogglePin(DockItem item)
    {
        var list = _s.DockPinned ??= new List<string>();
        if (item.Pinned) list.RemoveAll(p => string.Equals(p, item.LaunchPath, StringComparison.OrdinalIgnoreCase));
        else if (item.LaunchPath != null) list.Add(item.LaunchPath);
        _s.Save();
        Refresh();
    }

    private void OnBackgroundRightClick(object sender, MouseButtonEventArgs e) => App.ShowAppMenu();
}
