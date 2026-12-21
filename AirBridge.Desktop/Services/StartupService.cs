using Microsoft.Win32;

namespace AirBridge.Desktop.Services;

/// <summary>
/// "Launch at login" via the per-user Run key – the standard mechanism for unpackaged apps.
/// Exactly one value named "AirBridge" is ever written, so repeated toggling (or the
/// installer's option) can never create duplicate startup entries.
/// </summary>
public static class StartupService
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "AirBridge";
    public const string MinimizedArg = "--minimized";

    static string Command => $"\"{Environment.ProcessPath}\" {MinimizedArg}";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string s && s.Length > 0;
    }

    /// <summary>True when the registered command points at this executable.</summary>
    public static bool IsCurrent()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string s && string.Equals(s, Command, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        // Remove any stale entries from older builds (different casing / legacy names) first.
        foreach (var name in key.GetValueNames())
            if (string.Equals(name, ValueName, StringComparison.OrdinalIgnoreCase) || string.Equals(name, "AirBridge.exe", StringComparison.OrdinalIgnoreCase))
                key.DeleteValue(name, false);
        if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
    }
}
