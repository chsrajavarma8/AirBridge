using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;

namespace AirBridge.Host;

/// <summary>Settings for the terminal host, stored encrypted (see <see cref="PlatformDataProtection"/>).</summary>
public sealed class HostSettings
{
    public string? DownloadDir { get; set; }
    public int Port { get; set; } = 8765;
    public string? DeviceName { get; set; }
    public string Language { get; set; } = "en";
    public bool QuickSave { get; set; }
    public DuplicateMode Duplicates { get; set; } = DuplicateMode.Rename;
    public bool RequireEncryption { get; set; } = true;
    public bool ConfirmEveryConnection { get; set; }
    public bool BindToPairedAddress { get; set; } = true;
    public int IdleMinutes { get; set; } = 30;
    public int TrustDays { get; set; } = 30;
    public int InPageLimitMb { get; set; } = 512;
    public bool UseHttps { get; set; }
    /// <summary>Optional app PIN (desktop window only), stored as a salted PBKDF2 hash, never in clear.</summary>
    public string? PinHash { get; set; }
}

/// <summary>Live configuration for the server, backed by <see cref="HostSettings"/>.</summary>
public sealed class HostConfig : IServerConfig
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public string DataDir { get; }
    public IDataProtection Protection { get; }
    public HostSettings Value { get; }
    string File_ => Path.Combine(DataDir, "settings.json");

    public HostConfig(string? dataDir)
    {
        DataDir = dataDir ?? DefaultDataDir();
        Directory.CreateDirectory(DataDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Protection = new PlatformDataProtection(DataDir);
        Value = Load();
    }

    /// <summary>~/Library/Application Support/AirBridge (macOS), $XDG_CONFIG_HOME/airbridge or ~/.config/airbridge (Linux), %LOCALAPPDATA%\AirBridge (Windows).</summary>
    public static string DefaultDataDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "AirBridge");
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirBridge-Terminal");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "airbridge");
    }

    HostSettings Load()
    {
        try
        {
            if (File.Exists(File_) && Protection.Unprotect(File.ReadAllBytes(File_)) is { } json)
                return JsonSerializer.Deserialize<HostSettings>(json, Options) ?? new HostSettings();
        }
        catch (JsonException) { }
        return new HostSettings();
    }

    public void Save()
    {
        var tmp = File_ + ".tmp";
        File.WriteAllBytes(tmp, Protection.Protect(JsonSerializer.SerializeToUtf8Bytes(Value, Options)));
        File.Move(tmp, File_, true);
    }

    public string SessionsFile => Path.Combine(DataDir, "sessions.json");
    public string LogDir => Path.Combine(DataDir, "logs");

    // ------------------------------------------------------------------ IServerConfig

    public static string DefaultDownloadDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AirBridge");
    public string DownloadDir => string.IsNullOrWhiteSpace(Value.DownloadDir) ? DefaultDownloadDir : Value.DownloadDir!;
    public bool SenderFolders => false;
    public DuplicateMode Duplicates => Value.Duplicates;
    public bool QuickSave => Value.QuickSave;
    public int BufferSize => 256 * 1024;
    public string DeviceName => string.IsNullOrWhiteSpace(Value.DeviceName) ? Environment.MachineName : Value.DeviceName!;
    public string ServerName => "AirBridge";
    public long InPageDownloadLimit => Math.Clamp(Value.InPageLimitMb, 16, 2048) * 1024L * 1024;
    public string Language => Value.Language;
    public string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");
    public string LegalRoot => Path.Combine(AppContext.BaseDirectory, "Legal");
    public string AppVersion { get; } =
        typeof(HostConfig).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public bool PairingEnabled { get; set; } = true;
    public bool RequireEncryption => Value.RequireEncryption;
    public bool ConfirmEveryConnection => Value.ConfirmEveryConnection;
    public bool BindToPairedAddress => Value.BindToPairedAddress;
    public TimeSpan IdleTimeout => TimeSpan.FromMinutes(Math.Clamp(Value.IdleMinutes, 1, 24 * 60));
    public double TrustDays => Math.Clamp(Value.TrustDays, 1, 365);
    public X509Certificate2? HttpsCertificate { get; set; }
}
