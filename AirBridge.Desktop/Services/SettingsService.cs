using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AirBridge.Desktop.Models;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.Logging;

namespace AirBridge.Desktop.Services;

/// <summary>
/// Loads/saves <see cref="AppSettings"/> and exposes them to the server as its live configuration.
/// The file is encrypted for the current Windows user (DPAPI), so other accounts on the PC cannot
/// read or silently change it.
/// </summary>
public sealed class SettingsService : IServerConfig
{
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly ILogger _log;
    readonly Lock _gate = new();
    readonly Timer _saveTimer;

    /// <summary>%LOCALAPPDATA%\AirBridge. AIRBRIDGE_DATA_DIR overrides it (used by the automated acceptance tests).</summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("AIRBRIDGE_DATA_DIR") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirBridge");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string SessionsFile => Path.Combine(DataDir, "sessions.json");
    static string File_ => Path.Combine(DataDir, "settings.json");

    public AppSettings Value { get; }
    public static IDataProtection Protection { get; } = new PlatformDataProtection(DataDir);
    public event Action? Changed;

    public SettingsService(ILogger<SettingsService> log)
    {
        _log = log;
        Directory.CreateDirectory(DataDir);
        Value = Load();
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        if (_saveSoon) Flush();
    }

    bool _saveSoon;

    AppSettings Load()
    {
        try
        {
            if (File.Exists(File_))
            {
                var raw = File.ReadAllBytes(File_);
                // Files from older versions are plain JSON; they are re-saved protected.
                var json = PlatformDataProtection.IsProtected(raw) ? Protection.Unprotect(raw) : raw;
                if (json is null) throw new InvalidDataException("Settings could not be decrypted for this user");
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
                if (!PlatformDataProtection.IsProtected(raw)) _saveSoon = true;
                // Settings saved by earlier builds had no support details: fill in the defaults.
                if (string.IsNullOrWhiteSpace(loaded.SupportEmail)) loaded.SupportEmail = AppSettings.DefaultSupportEmail;
                if (string.IsNullOrWhiteSpace(loaded.ProjectWebsite)) loaded.ProjectWebsite = AppSettings.CreatorWebsite;
                return loaded;
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Settings file unreadable – using defaults");
            try { File.Copy(File_, File_ + ".bad", true); } catch { }
        }
        return new AppSettings();
    }

    /// <summary>Applies a change, persists it (debounced) and notifies listeners.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (_gate) change(Value);
        _saveTimer.Change(400, Timeout.Infinite);
        Changed?.Invoke();
    }

    public void Flush()
    {
        lock (_gate)
        {
            try
            {
                var tmp = File_ + ".tmp";
                File.WriteAllBytes(tmp, Protection.Protect(JsonSerializer.SerializeToUtf8Bytes(Value, Options)));
                File.Move(tmp, File_, true);
            }
            catch (Exception e) { _log.LogError(e, "Could not save settings"); }
        }
    }

    // ------------------------------------------------------------------ IServerConfig

    public static string DefaultDownloadDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AirBridge");

    public string DownloadDir => string.IsNullOrWhiteSpace(Value.DownloadDir) ? DefaultDownloadDir : Value.DownloadDir!;
    public bool SenderFolders => Value.SenderFolders;
    public DuplicateMode Duplicates => Value.Duplicates;
    public bool QuickSave => Value.QuickSave;
    public int BufferSize => Math.Clamp(Value.BufferKb, 16, 4096) * 1024;
    public string DeviceName => string.IsNullOrWhiteSpace(Value.DeviceName) ? Environment.MachineName : Value.DeviceName!.Trim();
    public string ServerName => string.IsNullOrWhiteSpace(Value.ServerName) ? "AirBridge" : Value.ServerName.Trim();
    public long InPageDownloadLimit => Math.Clamp(Value.InPageLimitMb, 16, 2048) * 1024L * 1024;
    public string Language => Value.Language;
    public string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");
    public string LegalRoot => Path.Combine(AppContext.BaseDirectory, "Legal");
    public bool PairingEnabled { get; set; } = true;
    public bool RequireEncryption => Value.RequireEncryption;
    public bool ConfirmEveryConnection => Value.ConfirmEveryConnection;
    public bool BindToPairedAddress => Value.BindToPairedAddress;
    public TimeSpan IdleTimeout => TimeSpan.FromMinutes(Math.Clamp(Value.IdleMinutes, 1, 24 * 60));
    public double TrustDays => Math.Clamp(Value.TrustDays, 1, 365);

    /// <summary>Set by <see cref="ShareService"/> before the server starts when HTTPS is on.</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? HttpsCertificate { get; set; }

    public string AppVersion => Version;

    public static string Version { get; } =
        typeof(SettingsService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static string Build { get; } =
        typeof(SettingsService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is { } v && v.Contains('+')
            ? v[(v.IndexOf('+') + 1)..][..Math.Min(12, v.Length - v.IndexOf('+') - 1)]
            : File.GetLastWriteTime(typeof(SettingsService).Assembly.Location).ToString("yyyyMMdd.HHmm");

    public static string Company { get; } =
        typeof(SettingsService).Assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "AirBridge";
}
