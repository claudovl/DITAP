using System;
using Microsoft.Win32;

namespace DITAP.Services;

/// <summary>Автозапуск через HKCU\...\Run — не требует прав администратора.</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "DITAP";
    private const string OldName = "DynamicIsland"; // имя до переименования

    /// <summary>Перенести автозапуск со старого имени (DynamicIsland) на новое.</summary>
    public static void MigrateFromOldName()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(OldName) is string)
            {
                key.DeleteValue(OldName, throwOnMissingValue: false);
                Set(true);
            }
        }
        catch { }
    }

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(Name, $"\"{exe}\"");
        else
            key.DeleteValue(Name, throwOnMissingValue: false);
    }
}
