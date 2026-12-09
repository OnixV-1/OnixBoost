using System;
using System.IO;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace OnixBoost.Services;

/// <summary>HKCU Run — start OnixBoost with Windows (no admin).</summary>
public static class WindowsAutostart
{
    private const string ValueName = "OnixBoost";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
#if WINDOWS
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) != null;
        }
        catch { return false; }
#else
        return false;
#endif
    }

    public static void SetEnabled(bool enabled)
    {
#if WINDOWS
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey)
                ?? throw new InvalidOperationException("Run key");
            if (enabled)
            {
                var exe = Environment.ProcessPath
                           ?? Path.Combine(AppPaths.Root, "OnixBoost.exe");
                key.SetValue(ValueName, "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Logger.Info("autostart: " + ex.Message);
            throw;
        }
#else
        _ = enabled;
#endif
    }
}
