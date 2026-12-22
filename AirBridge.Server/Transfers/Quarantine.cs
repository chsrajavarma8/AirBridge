using System.Runtime.InteropServices;
using System.Text;

namespace AirBridge.Server.Transfers;

/// <summary>macOS quarantine attribute (com.apple.quarantine), the same mark browsers put on downloads.</summary>
static class Quarantine
{
    const string Name = "com.apple.quarantine";

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    static extern int SetXattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value, nuint size, uint position, int options);

    /// <summary>The attribute value: flags 0081 (downloaded, not yet approved), time, agent name.</summary>
    internal static string Value(DateTimeOffset now) => $"0081;{now.ToUnixTimeSeconds():x8};AirBridge;";

    public static void Mark(string path)
    {
        var value = Encoding.UTF8.GetBytes(Value(DateTimeOffset.UtcNow));
        if (SetXattr(path, Name, value, (nuint)value.Length, 0, 0) != 0)
            throw new IOException($"setxattr failed ({Marshal.GetLastWin32Error()})");
    }
}
