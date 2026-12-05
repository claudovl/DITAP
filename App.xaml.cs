using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using DITAP.Dock;
using DITAP.Services;
using ManagedShell;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DITAP;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private Forms.NotifyIcon? _tray;
    private IslandWindow? _island;
    private SettingsWindow? _settingsWindow;

    public static AppSettings Settings { get; private set; } = new();
    public static MediaService Media { get; } = new();
    public static WeatherService Weather { get; } = new();
    public static NotificationService Notifications { get; } = new();
    public static TaskbarController Taskbar { get; } = new();
    public static DockWindow? DockWin { get; private set; }
    public static IslandWindow? Island => (Current as App)?._island;
    /// <summary>ManagedShell: перехват значков трея для собственного выпадающего окна.</summary>
    public static ShellManager? Shell { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, "DITAP.SingleInstance", out bool isFirst);
        if (!isFirst) { Shutdown(); return; }

        Settings = AppSettings.Load();
        AutoStart.MigrateFromOldName();

        // Панель задач Windows обязательно возвращаем — даже при падении
        AppDomain.CurrentDomain.UnhandledException += (_, _) => EmergencyRestore();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EmergencyRestore();
        DispatcherUnhandledException += (_, _) => EmergencyRestore();

        if (Settings.Blur) WallpaperBackdrop.Start();

        _island = new IslandWindow();
        _island.Show();

        if (Settings.DockEnabled)
        {
            if (Settings.DockHideTaskbar) Taskbar.Hide(Settings);
            StartTrayHost();
            DockWin = new DockWindow();
            DockWin.Show();
        }
        else if (Settings.NativeTaskbarHiddenByUs)
        {
            // док выключили, а панель осталась скрытой с прошлого раза — вернуть
            Taskbar.Hide(Settings);
            Taskbar.Restore(Settings);
        }

        CreateTray();

        _ = Media.InitAsync();
        Weather.Start(Settings);
        _ = Notifications.InitAsync();

        // После запуска в памяти остаётся много одноразового (загрузка XAML, иконок, обоев) — отдаём системе
        var trim = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        trim.Tick += (_, _) => { trim.Stop(); TrimMemory(); };
        trim.Start();
    }

    private static void StartTrayHost()
    {
        if (!string.Equals(Settings.DockTrayMode, "Own", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Shell = new ShellManager(new ShellConfig
            {
                EnableTrayService = true,
                AutoStartTrayService = true,
                PinnedNotifyIcons = ManagedShell.WindowsTray.NotificationArea.DEFAULT_PINNED,
                EnableTasksService = false,   // окна мы перечисляем сами
                AutoStartTasksService = false,
                EnableWin11DpiWorkaround = false
            });
            if (Shell.NotificationArea == null || Shell.NotificationArea.IsFailed) Shell = null;
        }
        catch { Shell = null; } // не вышло — кнопка трея откроет системное окно
    }

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private static void TrimMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    private static void EmergencyRestore()
    {
        try { Shell?.Dispose(); Shell = null; } catch { } // значки вернутся в трей Проводника
        try { DockWin?.ReleaseAppBar(); } catch { }
        try { Taskbar.Restore(Settings); } catch { }
    }

    /// <summary>Меню программы. Вызывается из трея и по правому клику на островке/доке
    /// (когда панель задач скрыта, значок в трее не виден).</summary>
    public static void ShowAppMenu()
    {
        if (Current is App app && app._tray?.ContextMenuStrip is { } menu)
            menu.Show(Forms.Cursor.Position);
    }

    public static void OpenSettings()
    {
        if (Current is not App app) return;
        if (app._settingsWindow == null)
        {
            app._settingsWindow = new SettingsWindow();
            app._settingsWindow.Closed += (_, _) => app._settingsWindow = null;
            app._settingsWindow.Show();
        }
        app._settingsWindow.Activate();
    }

    public static void RestartApp()
    {
        if (Current is App app) app.ExitApp(restart: true);
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();

        var settingsItem = new Forms.ToolStripMenuItem("Настройки…", null, (_, _) => OpenSettings());
        settingsItem.Font = new Drawing.Font(settingsItem.Font, Drawing.FontStyle.Bold);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add("Тестовое уведомление", null, (_, _) =>
            _island?.ShowNotification("DITAP", "Привет!", "Так будут выглядеть уведомления на островке"));

        menu.Items.Add("Обновить погоду", null, (_, _) => _ = Weather.RefreshAsync());

        var autostart = new Forms.ToolStripMenuItem("Запускать вместе с Windows")
        {
            Checked = AutoStart.IsEnabled,
            CheckOnClick = true
        };
        autostart.CheckedChanged += (_, _) => AutoStart.Set(autostart.Checked);
        menu.Items.Add(autostart);
        menu.Opening += (_, _) => autostart.Checked = AutoStart.IsEnabled; // могли поменять в окне настроек

        menu.Items.Add("Статус уведомлений", null, (_, _) =>
            Forms.MessageBox.Show(Notifications.Status, "DITAP"));

        menu.Items.Add("Перезапустить", null, (_, _) =>
        {
            ExitApp(restart: true);
        });

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход (вернуть панель задач)", null, (_, _) => ExitApp());

        _tray = new Forms.NotifyIcon
        {
            Icon = BuildTrayIcon(),
            Text = "DITAP",
            Visible = true,
            ContextMenuStrip = menu
        };
    }

    /// <summary>Рисует маленькую «пилюлю» для трея, чтобы не таскать .ico в проекте.</summary>
    private static Drawing.Icon BuildTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var path = new Drawing.Drawing2D.GraphicsPath();
            var r = new Drawing.RectangleF(2, 10, 28, 12);
            float d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 90, 180);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            path.CloseFigure();
            using var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 20, 20, 24));
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(200, 255, 255, 255), 1.5f);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
            using var dot = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 80, 220, 120));
            g.FillEllipse(dot, 21, 13.5f, 5, 5);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    private void ExitApp(bool restart = false)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        Weather.Stop();
        Notifications.Stop();
        DockWin?.Close();
        EmergencyRestore();

        if (restart && Environment.ProcessPath is { } exe)
        {
            _singleInstance?.ReleaseMutex();
            _singleInstance?.Dispose();
            _singleInstance = null;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        EmergencyRestore();
        _tray?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
