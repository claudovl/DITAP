using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DITAP.Interop;
using Drawing = System.Drawing;

namespace DITAP.Dock;

public sealed record ShortcutInfo(string Target, string IconPath, int IconIndex);

/// <summary>Иконки приложений и ярлыков (с кэшем) + имена приложений.</summary>
public static class AppIcons
{
    private const int IconSize = 96; // с запасом под 150–200% масштаб
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? ForFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out var cached)) return cached;

        ImageSource? img = null;
        try
        {
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var sc = ResolveShortcut(path);
                if (sc != null && !string.IsNullOrEmpty(sc.IconPath) && File.Exists(sc.IconPath))
                    img = Extract(sc.IconPath, sc.IconIndex);
                if (img == null && sc != null && File.Exists(sc.Target))
                    img = Extract(sc.Target, 0);
                if (img == null)
                    img = FromIcon(Drawing.Icon.ExtractAssociatedIcon(path)); // UWP-ярлыки
            }
            else if (File.Exists(path))
            {
                img = Extract(path, 0) ?? FromIcon(Drawing.Icon.ExtractAssociatedIcon(path));
            }
        }
        catch { /* нет доступа к файлу (WindowsApps и т.п.) */ }

        Cache[path] = img;
        return img;
    }

    /// <summary>Иконка, которую окно само сообщает системе (запасной вариант).</summary>
    public static ImageSource? ForWindow(IntPtr hwnd, string cacheKey)
    {
        string key = "wnd:" + cacheKey;
        if (Cache.TryGetValue(key, out var cached)) return cached;

        IntPtr h = IntPtr.Zero;
        foreach (int kind in new[] { 1 /* ICON_BIG */, 2 /* ICON_SMALL2 */ })
        {
            NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_GETICON, (IntPtr)kind, IntPtr.Zero, 2 /* SMTO_ABORTIFHUNG */, 100, out h);
            if (h != IntPtr.Zero) break;
        }
        if (h == IntPtr.Zero) h = NativeMethods.GetClassLongPtr(hwnd, -14 /* GCLP_HICON */);

        ImageSource? img = null;
        if (h != IntPtr.Zero)
        {
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var copy = new WriteableBitmap(src);
                copy.Freeze();
                img = copy;
            }
            catch { }
        }
        Cache[key] = img;
        return img;
    }

    private static ImageSource? Extract(string file, int index)
    {
        try { return FromIcon(Drawing.Icon.ExtractIcon(file, index, IconSize)); }
        catch { return null; }
    }

    private static ImageSource? FromIcon(Drawing.Icon? icon)
    {
        if (icon == null) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var copy = new WriteableBitmap(src); // копия пикселей — можно освободить HICON
            copy.Freeze();
            return copy;
        }
        finally { icon.Dispose(); }
    }

    public static ShortcutInfo? ResolveShortcut(string lnk)
    {
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            shell = Activator.CreateInstance(type);
            dynamic sh = shell!;
            dynamic sc = sh.CreateShortcut(lnk);
            string target = Environment.ExpandEnvironmentVariables((string)sc.TargetPath ?? "");
            string iconLoc = (string)sc.IconLocation ?? "";
            Marshal.FinalReleaseComObject(sc);

            string iconPath = "";
            int iconIndex = 0;
            int comma = iconLoc.LastIndexOf(',');
            if (comma > 0)
            {
                iconPath = Environment.ExpandEnvironmentVariables(iconLoc[..comma]);
                int.TryParse(iconLoc[(comma + 1)..], out iconIndex);
            }
            return new ShortcutInfo(target, iconPath, iconIndex);
        }
        catch { return null; }
        finally { if (shell != null) Marshal.FinalReleaseComObject(shell); }
    }

    public static string AppName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (Names.TryGetValue(path, out var n)) return n;

        string name = Path.GetFileNameWithoutExtension(path);
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40) name = desc.Trim();
            }
            catch { }
        }
        Names[path] = name;
        return name;
    }
}
