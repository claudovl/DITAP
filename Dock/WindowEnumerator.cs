using System;
using System.Collections.Generic;
using System.Text;
using DITAP.Interop;
using static DITAP.Interop.NativeMethods;

namespace DITAP.Dock;

public sealed class AppWindow
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = "";
    public string ExePath { get; init; } = "";
    public bool IsMinimized { get; init; }
}

/// <summary>Находит «настоящие» окна приложений — те, что Windows показала бы на панели задач.</summary>
public static class WindowEnumerator
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationManager_ImmersiveShellWindow",
        "Internet Explorer_Hidden", "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow", "NotifyIconOverflowWindow"
    };

    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private static readonly Dictionary<uint, string> ExeCache = new();

    private static List<AppWindow>? _cache;
    private static long _cacheTick;

    /// <summary>
    /// То же, что GetAppWindows, но один общий снимок на ~250 мс для дока, островка и автоскрытия
    /// (раньше каждый перечислял окна сам). Вызывать из UI-потока.
    /// </summary>
    public static List<AppWindow> GetAppWindowsCached(int maxAgeMs = 250)
    {
        long now = Environment.TickCount64;
        if (_cache == null || now - _cacheTick > maxAgeMs)
        {
            _cache = GetAppWindows();
            _cacheTick = now;
        }
        return _cache;
    }

    /// <summary>Окна в z-порядке: первое — самое верхнее (последнее активное).</summary>
    public static List<AppWindow> GetAppWindows()
    {
        var list = new List<AppWindow>();
        EnumWindows((h, _) =>
        {
            if (IsAppWindow(h, out uint pid))
            {
                list.Add(new AppWindow
                {
                    Handle = h,
                    Title = GetTitle(h),
                    ExePath = ResolveExe(h, pid),
                    IsMinimized = IsIconic(h)
                });
            }
            return true;
        }, IntPtr.Zero);

        if (ExeCache.Count > 500) ExeCache.Clear();
        return list;
    }

    private static bool IsAppWindow(IntPtr h, out uint pid)
    {
        pid = 0;
        if (!IsWindowVisible(h)) return false;
        if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;

        int ex = GetWindowLong(h, GWL_EXSTYLE);
        bool appWindow = (ex & WS_EX_APPWINDOW) != 0;
        if (!appWindow && ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_NOACTIVATE) != 0)) return false;

        if (GetWindowTextLength(h) == 0) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false; // другие рабочие столы, фоновые UWP
        if (IgnoredClasses.Contains(ClassOf(h))) return false;

        GetWindowThreadProcessId(h, out pid);
        return pid != OwnPid;
    }

    private static string GetTitle(IntPtr h)
    {
        int len = GetWindowTextLength(h);
        var sb = new StringBuilder(len + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ResolveExe(IntPtr h, uint pid)
    {
        string exe = ExeForPid(pid);

        // UWP-приложения живут внутри ApplicationFrameHost — ищем настоящий процесс в дочерних окнах
        if (exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            string real = exe;
            EnumChildWindows(h, (child, _) =>
            {
                GetWindowThreadProcessId(child, out uint cpid);
                if (cpid != pid && cpid != 0)
                {
                    real = ExeForPid(cpid);
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            exe = real;
        }
        return exe;
    }

    public static string ExeForPid(uint pid)
    {
        if (ExeCache.TryGetValue(pid, out var cached)) return cached;
        string result = "";
        IntPtr hp = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hp != IntPtr.Zero)
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(hp, 0, sb, ref size)) result = sb.ToString();
            CloseHandle(hp);
        }
        ExeCache[pid] = result;
        return result;
    }
}
