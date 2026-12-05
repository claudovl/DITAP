using System;
using System.Runtime.InteropServices;
using static DITAP.Interop.NativeMethods;

namespace DITAP.Dock;

/// <summary>
/// Резервирует полосу внизу экрана (как это делает панель задач),
/// чтобы развёрнутые окна заканчивались над доком, а не под ним.
/// </summary>
public sealed class AppBar
{
    private IntPtr _hwnd;
    private bool _registered;
    private int _heightPx;

    public uint CallbackMessage { get; private set; }

    public void Register(IntPtr hwnd)
    {
        _hwnd = hwnd;
        CallbackMessage = RegisterWindowMessage("DITAP.AppBar");
        var abd = New();
        abd.uCallbackMessage = CallbackMessage;
        SHAppBarMessage(ABM_NEW, ref abd);
        _registered = true;
    }

    public void Reserve(int heightPx)
    {
        if (!_registered) return;
        _heightPx = heightPx;
        var mi = MonitorOf(_hwnd);

        var abd = New();
        abd.uEdge = ABE_BOTTOM;
        abd.rc = new RECT
        {
            Left = mi.rcMonitor.Left,
            Right = mi.rcMonitor.Right,
            Bottom = mi.rcMonitor.Bottom,
            Top = mi.rcMonitor.Bottom - heightPx
        };
        SHAppBarMessage(ABM_QUERYPOS, ref abd);
        abd.rc.Top = abd.rc.Bottom - heightPx;
        SHAppBarMessage(ABM_SETPOS, ref abd);
    }

    public void Refresh() => Reserve(_heightPx);

    public void Unregister()
    {
        if (!_registered) return;
        var abd = New();
        SHAppBarMessage(ABM_REMOVE, ref abd);
        _registered = false;
    }

    private APPBARDATA New() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd };
}
