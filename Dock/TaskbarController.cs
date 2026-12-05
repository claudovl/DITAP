using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using DITAP.Services;
using static DITAP.Interop.NativeMethods;

namespace DITAP.Dock;

/// <summary>
/// Прячет стандартную панель задач Windows и возвращает её при выходе.
/// Панель переводится в режим автоскрытия (чтобы освободить место у края экрана) и скрывается.
/// Если программа упадёт — при следующем запуске исходное состояние восстановится из settings.json.
/// </summary>
public sealed class TaskbarController
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _hidden;
    private bool _restoreAutoHide;
    private bool _peeking;
    private DateTime _peekStarted;

    private static readonly HashSet<string> TrayUiClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "TopLevelWindowForOverflowXamlIsland", // Win11: окно скрытых значков трея
        "NotifyIconOverflowWindow",            // Win10: то же
        "Xaml_WindowedPopupClass"              // всплывающие меню значков
    };

    public bool IsHidden => _hidden;

    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    /// <summary>Панель задач Проводника (не наш Shell_TrayWnd от ManagedShell).</summary>
    private static IntPtr ExplorerTray()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (ClassOf(h) == "Shell_TrayWnd")
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid != OwnPid) { found = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public void Hide(AppSettings s)
    {
        var tray = ExplorerTray();
        if (tray == IntPtr.Zero) return;

        if (s.NativeTaskbarHiddenByUs)
            _restoreAutoHide = s.TaskbarWasAutoHide; // остался флаг с прошлого (аварийного) запуска
        else
        {
            _restoreAutoHide = (GetState(tray) & ABS_AUTOHIDE) != 0;
            s.TaskbarWasAutoHide = _restoreAutoHide;
        }
        s.NativeTaskbarHiddenByUs = true;
        s.Save();

        SetState(tray, ABS_AUTOHIDE);
        HideAll();
        _hidden = true;

        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private void Tick()
    {
        if (!_hidden) return;

        if (_peeking)
        {
            // держим панель, пока пользователь работает с треем
            bool busy = TrayUiClasses.Contains(ClassOf(GetForegroundWindow()));
            if (busy || (DateTime.Now - _peekStarted).TotalSeconds < 2) return;
            _peeking = false;
        }
        HideAll(); // Проводник иногда показывает панель обратно (например, после перезапуска)
    }

    /// <summary>
    /// Открыть системное окно со скрытыми значками трея:
    /// ненадолго показываем панель и нажимаем Win+B → Enter (фокус на «^» и открыть).
    /// </summary>
    public void OpenTrayOverflow()
    {
        var tray = ExplorerTray();
        if (tray == IntPtr.Zero) return;

        _peeking = true;
        _peekStarted = DateTime.Now;
        if (_hidden) ShowWindow(tray, SW_SHOWNA);

        PressWin((byte)'B');
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        t.Tick += (_, _) => { t.Stop(); PressKey(VK_RETURN); };
        t.Start();
    }

    public void Restore(AppSettings s)
    {
        if (!_hidden) return;
        _hidden = false;
        try { _timer.Stop(); } catch { }

        var tray = ExplorerTray();
        if (tray != IntPtr.Zero) SetState(tray, _restoreAutoHide ? ABS_AUTOHIDE : ABS_ALWAYSONTOP);
        foreach (var h in Trays()) ShowWindow(h, SW_SHOWNA);

        s.NativeTaskbarHiddenByUs = false;
        s.Save();
    }

    private static void HideAll()
    {
        foreach (var h in Trays())
            if (IsWindowVisible(h)) ShowWindow(h, SW_HIDE);
    }

    private static List<IntPtr> Trays()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            var c = ClassOf(h);
            if (c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid != OwnPid) list.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static int GetState(IntPtr tray)
    {
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = tray };
        return (int)SHAppBarMessage(ABM_GETSTATE, ref abd);
    }

    private static void SetState(IntPtr tray, int state)
    {
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = tray, lParam = (IntPtr)state };
        SHAppBarMessage(ABM_SETSTATE, ref abd);
    }
}
