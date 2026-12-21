using System.Runtime.InteropServices;
using System.Text;
using AirBridge.Desktop.Models;
using AirBridge.Desktop.Services;
using AirBridge.Server.Networking;
using AirBridge.Server.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Windows.UI;

namespace AirBridge.Desktop.ViewModels;

public sealed record Choice(string Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Settings categories A–G. Each setter persists immediately and applies its effect live.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    readonly SettingsService _s;
    readonly ThemeService _theme;
    readonly ShareService _share;
    readonly PinService _pin;
    AppSettings V => _s.Value;

    public Localizer Loc { get; }
    public HomeViewModel Home { get; }

    public SettingsViewModel(SettingsService s, ThemeService theme, ShareService share, PinService pin, Localizer loc, HomeViewModel home)
    {
        _s = s;
        _theme = theme;
        _share = share;
        _pin = pin;
        Loc = loc;
        Home = home;
        _portText = V.Port;
        loc.PropertyChanged += (_, _) => RaiseAll();
        theme.AnimationsChanged += () => OnPropertyChanged(nameof(AnimationsNote));
    }

    void RaiseAll() => OnPropertyChanged(string.Empty);

    void Set(Action<AppSettings> change, Action? apply = null, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        _s.Update(change);
        apply?.Invoke();
        OnPropertyChanged(name);
    }

    // ------------------------------------------------------------------ A. Appearance

    public int ThemeIndex
    {
        get => (int)V.Theme;
        set { if (value >= 0 && value != (int)V.Theme) Set(s => s.Theme = (ThemeMode)value, _theme.ApplyTheme); }
    }

    public IReadOnlyList<Choice> AccentPresets => ThemeService.Presets.Select(p => new Choice(p.Hex, Loc[p.Key])).ToList();

    public bool UseCustomAccent
    {
        get => V.AccentColor is not null;
        set
        {
            if (value == UseCustomAccent) return;
            Set(s => s.AccentColor = value ? ThemeService.ToHex(AccentColor) : null, _theme.ApplyAccent);
            OnPropertyChanged(nameof(AccentColor));
        }
    }

    public Color AccentColor
    {
        get => ThemeService.TryParse(V.AccentColor, out var c) ? c
            : Microsoft.UI.Xaml.Application.Current.Resources["SystemAccentColor"] is Color sys ? sys : Color.FromArgb(255, 0, 120, 212);
        set
        {
            var hex = ThemeService.ToHex(value);
            if (hex == V.AccentColor) return;
            Set(s => s.AccentColor = hex, _theme.ApplyAccent);
            OnPropertyChanged(nameof(UseCustomAccent));
        }
    }

    public void ApplyPreset(string hex)
    {
        Set(s => s.AccentColor = hex.Length == 0 ? null : hex, _theme.ApplyAccent, nameof(AccentColor));
        OnPropertyChanged(nameof(UseCustomAccent));
    }

    public int BackdropIndex
    {
        get => (int)V.Backdrop;
        set { if (value >= 0 && value != (int)V.Backdrop) Set(s => s.Backdrop = (BackdropKind)value, _theme.ApplyBackdrop); }
    }

    public bool UseTint
    {
        get => V.BackgroundTint is not null;
        set
        {
            if (value == UseTint) return;
            Set(s => s.BackgroundTint = value ? ThemeService.ToHex(TintColor) : null, _theme.ApplyTint);
        }
    }

    Color _lastTint = Color.FromArgb(255, 0, 120, 212);
    public Color TintColor
    {
        get => ThemeService.TryParse(V.BackgroundTint, out var c) ? c : _lastTint;
        set
        {
            _lastTint = value;
            if (!UseTint) return;
            Set(s => s.BackgroundTint = ThemeService.ToHex(value), _theme.ApplyTint);
        }
    }

    public bool AlwaysOnTop
    {
        get => V.AlwaysOnTop;
        set => Set(s => s.AlwaysOnTop = value, _theme.ApplyWindowOptions);
    }

    public bool RememberWindowPlacement
    {
        get => V.RememberWindowPlacement;
        set => Set(s => { s.RememberWindowPlacement = value; if (!value) s.WindowBounds = null; });
    }

    public bool Animations
    {
        get => V.Animations;
        set => Set(s => s.Animations = value, () => _theme.ApplyAll());
    }

    public string? AnimationsNote => _theme.SystemAnimationsEnabled ? null : Loc["Appearance.SystemReducedMotion"];

    // ------------------------------------------------------------------ B. Language

    public IReadOnlyList<LanguageOption> Languages => Localizer.Languages;

    public LanguageOption Language
    {
        get => Localizer.Languages.FirstOrDefault(l => l.Code == V.Language) ?? Localizer.Languages[0];
        set
        {
            if (value is null || value.Code == V.Language) return;
            _s.Update(s => s.Language = value.Code);
            Loc.SetLanguage(value.Code);
            _share.Server.BroadcastState(); // phones follow the laptop's language
        }
    }

    // ------------------------------------------------------------------ C. Files

    public string DownloadDir => _s.DownloadDir;
    public bool IsDefaultDownloadDir => string.IsNullOrWhiteSpace(V.DownloadDir);

    public void SetDownloadDir(string? dir)
    {
        Set(s => s.DownloadDir = dir, null, nameof(DownloadDir));
        OnPropertyChanged(nameof(IsDefaultDownloadDir));
    }

    [RelayCommand]
    void ResetDownloadDir() => SetDownloadDir(null);

    [RelayCommand]
    void OpenDownloadDir() => Shell.OpenFolder(DownloadDir);

    public bool SenderFolders
    {
        get => V.SenderFolders;
        set => Set(s => s.SenderFolders = value);
    }

    public bool AskBeforeOverwrite
    {
        get => V.Duplicates == DuplicateMode.Ask;
        set => Set(s => s.Duplicates = value ? DuplicateMode.Ask : DuplicateMode.Rename);
    }

    public bool QuickSave
    {
        get => V.QuickSave;
        set => Set(s => s.QuickSave = value, _share.Server.BroadcastState);
    }

    public bool OpenFolderAfterSave
    {
        get => V.OpenFolderAfterSave;
        set => Set(s => s.OpenFolderAfterSave = value);
    }

    public double BufferKb
    {
        get => V.BufferKb;
        set { if (!double.IsNaN(value)) Set(s => s.BufferKb = Math.Clamp((int)value, 16, 4096)); }
    }

    public double InPageLimitMb
    {
        get => V.InPageLimitMb;
        set { if (!double.IsNaN(value)) Set(s => s.InPageLimitMb = Math.Clamp((int)value, 16, 2048), _share.Server.BroadcastState); }
    }

    // ------------------------------------------------------------------ D. Network

    public string DeviceName
    {
        get => _s.DeviceName;
        set => Set(s => s.DeviceName = string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(60, value.Trim().Length)], _share.Server.BroadcastState);
    }

    public string ServerName
    {
        get => _s.ServerName;
        set => Set(s => s.ServerName = string.IsNullOrWhiteSpace(value) ? "AirBridge" : value.Trim()[..Math.Min(60, value.Trim().Length)]);
    }

    double _portText;
    public double PortValue
    {
        get => _portText;
        set => SetProperty(ref _portText, value);
    }

    [ObservableProperty] public partial string? PortMessage { get; private set; }

    [RelayCommand]
    async Task ApplyPort()
    {
        if (double.IsNaN(PortValue) || PortValue is < 1024 or > 65535)
        {
            PortMessage = Loc["Network.PortRange"];
            return;
        }
        var port = (int)PortValue;
        _s.Update(s => s.Port = port);
        PortMessage = null;
        if (_share.Server.Running) await _share.RestartServerAsync(port);
        if (_share.Server.Port is { } actual && actual != port) PortMessage = Loc.F("Network.PortInUse", port, actual);
    }

    [RelayCommand]
    async Task StartServer() => await _share.StartServerAsync();

    public Task StopServerAsync() => _share.StopServerAsync();

    [RelayCommand]
    async Task RestartServer() => await _share.RestartServerAsync();

    [RelayCommand]
    void RefreshNetwork() => _share.RefreshNetwork();

    [RelayCommand]
    async Task RunDiagnostics() => await _share.RunDiagnosticsAsync();

    [RelayCommand]
    async Task AllowFirewall() => await _share.AllowThroughFirewallAsync();

    /// <summary>Issues fresh codes for every phone currently waiting to pair (the old codes stop working).</summary>
    [RelayCommand]
    void RegeneratePairingCodes()
    {
        foreach (var p in _share.Pairing.List().Where(p => p.Status == AirBridge.Server.PairingStatus.Pending)) _share.Pairing.Regenerate(p.Id);
    }

    public bool PairingEnabled
    {
        get => _share.PairingEnabled;
        set { _share.PairingEnabled = value; OnPropertyChanged(); }
    }

    public string BoundAddresses => string.Join(", ", _share.Server.Status.BoundAddresses);

    public string DiagnosticsText
    {
        get
        {
            var d = _share.Diagnostics;
            if (d.CheckedAt is null) return Loc["Diag.NotRun"];
            var fw = d.Firewall switch { FirewallState.Present => Loc["Diag.FwOk"], FirewallState.Missing => Loc["Diag.FwMissing"], _ => Loc["Common.Unknown"] };
            var reach = d.SelfReachable switch { true => Loc["Diag.ReachOk"], false => Loc["Diag.ReachFail"], _ => Loc["Common.Unknown"] };
            return Loc.F("Diag.Summary", d.NetworkCategory, fw, reach, d.CheckedAt.Value.LocalDateTime.ToString("T"));
        }
    }

    public string IsolationNote => Loc["Diag.Isolation"];

    public void RefreshNetworkInfo()
    {
        OnPropertyChanged(nameof(DiagnosticsText));
        OnPropertyChanged(nameof(BoundAddresses));
        OnPropertyChanged(nameof(PairingEnabled));
    }

    // ------------------------------------------------------------------ E. Security

    public bool PinEnabled => _pin.Enabled;
    public void RaisePin() => OnPropertyChanged(nameof(PinEnabled));

    public bool RequireEncryption => V.RequireEncryption;
    public void SetEncryption(bool on) => Set(s => s.RequireEncryption = on, () => OnPropertyChanged(nameof(RequireEncryption)));

    public bool ConfirmEveryConnection
    {
        get => V.ConfirmEveryConnection;
        set => Set(s => s.ConfirmEveryConnection = value);
    }

    public bool BindToPairedAddress
    {
        get => V.BindToPairedAddress;
        set => Set(s => s.BindToPairedAddress = value);
    }

    public static readonly int[] IdleOptions = [5, 15, 30, 60, 240];
    public IReadOnlyList<string> IdleLabels => IdleOptions.Select(m => m < 60 ? Loc.F("Security.Minutes", m) : Loc.F("Security.Hours", m / 60)).ToList();

    public int IdleIndex
    {
        get
        {
            var i = Array.IndexOf(IdleOptions, V.IdleMinutes);
            return i < 0 ? 2 : i;
        }
        set { if (value >= 0 && value < IdleOptions.Length) Set(s => s.IdleMinutes = IdleOptions[value]); }
    }

    public static readonly int[] TrustOptions = [1, 7, 30, 90, 365];
    public IReadOnlyList<string> TrustLabels => TrustOptions.Select(d => Loc.F("Security.Days", d)).ToList();

    public int TrustIndex
    {
        get
        {
            var i = Array.IndexOf(TrustOptions, V.TrustDays);
            return i < 0 ? 2 : i;
        }
        set { if (value >= 0 && value < TrustOptions.Length) Set(s => s.TrustDays = TrustOptions[value]); }
    }

    public bool UseHttps => V.UseHttps;
    public string HttpsFingerprint => _share.CertificateFingerprint ?? Loc["Security.HttpsNoCert"];

    /// <summary>Turns HTTPS on or off and restarts sharing so the new address (http/https) takes effect.</summary>
    public async Task SetHttpsAsync(bool on)
    {
        Set(s => s.UseHttps = on);
        if (_share.Server.Running) await _share.RestartServerAsync();
        OnPropertyChanged(nameof(UseHttps));
        OnPropertyChanged(nameof(HttpsFingerprint));
    }

    public string LogsSizeText
    {
        get
        {
            try
            {
                var bytes = Directory.Exists(SettingsService.LogDir)
                    ? new DirectoryInfo(SettingsService.LogDir).EnumerateFiles().Sum(f => f.Length) : 0;
                return Loc.F("Support.LogsSize", Fmt.Bytes(bytes));
            }
            catch { return ""; }
        }
    }

    /// <summary>Deletes all log files (the one in use is emptied).</summary>
    [RelayCommand]
    void DeleteLogs()
    {
        if (Directory.Exists(SettingsService.LogDir))
            foreach (var f in Directory.EnumerateFiles(SettingsService.LogDir))
            {
                try { File.Delete(f); }
                catch (IOException) { try { using var fs = new FileStream(f, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); fs.SetLength(0); } catch { } }
                catch (UnauthorizedAccessException) { }
            }
        OnPropertyChanged(nameof(LogsSizeText));
        SupportMessage = Loc["Support.LogsDeleted"];
    }

    public void SetQuickSaveAllowed(string deviceId, bool allowed) => _share.Sessions.SetQuickSaveAllowed(deviceId, allowed);
    public void Disconnect(string deviceId) => _share.Disconnect(deviceId);
    public void DisconnectAll() => _share.ForgetAllDevices();

    // ------------------------------------------------------------------ F. Startup

    public bool LaunchAtLogin
    {
        get => StartupService.IsEnabled();
        set
        {
            try { StartupService.Set(value); } catch { }
            Set(s => s.LaunchAtLogin = value);
        }
    }

    public bool StartMinimized
    {
        get => V.StartMinimized;
        set => Set(s => s.StartMinimized = value);
    }

    public bool AutoStartServer
    {
        get => V.AutoStartServer;
        set => Set(s => s.AutoStartServer = value);
    }

    public bool AutoEnablePairing
    {
        get => V.AutoEnablePairing;
        set => Set(s => s.AutoEnablePairing = value);
    }

    // ------------------------------------------------------------------ G. About & support

    public string AppVersion => SettingsService.Version;
    public string AppBuild => SettingsService.Build;
    public string Developer => SettingsService.Company;
    public string OsInfo => $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})";
    public string RuntimeInfo => $"{RuntimeInformation.FrameworkDescription} · Windows App SDK 1.8 · WinUI 3";
    public string ServerInfo => _share.Server.Running
        ? $"ASP.NET Core Kestrel · {Home.Url} · {Loc["About.Bound"]} {BoundAddresses}"
        : $"ASP.NET Core Kestrel · {Loc["Server.Stopped"]}";
    public string MachineInfo => $"{Environment.MachineName} · {Environment.ProcessorCount} CPU · {Environment.UserName}";
    public string DataFolder => SettingsService.DataDir;

    public string SupportEmail
    {
        get => V.SupportEmail ?? "";
        set => Set(s => s.SupportEmail = string.IsNullOrWhiteSpace(value) ? null : value.Trim(), () => OnPropertyChanged(nameof(HasSupportEmail)));
    }

    public string ProjectWebsite
    {
        get => V.ProjectWebsite ?? "";
        set => Set(s => s.ProjectWebsite = string.IsNullOrWhiteSpace(value) ? null : value.Trim(), () => OnPropertyChanged(nameof(HasWebsite)));
    }

    public bool HasSupportEmail => V.SupportEmail is { } e && e.Contains('@') && !e.Any(char.IsWhiteSpace);
    public bool HasWebsite => Uri.TryCreate(V.ProjectWebsite, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";

    [ObservableProperty] public partial string? SupportMessage { get; private set; }

    public string DiagnosticReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"AirBridge {AppVersion} (build {AppBuild})");
        sb.AppendLine(OsInfo);
        sb.AppendLine(RuntimeInfo);
        sb.AppendLine($"Server: {(_share.Server.Running ? "running" : "stopped")}, port {_share.Server.Port?.ToString() ?? "-"}");
        sb.AppendLine($"Interfaces: {string.Join("; ", _share.Network.State.Interfaces.Select(i => $"{i.Name} {i.Kind} {i.Cidr}"))}");
        var d = _share.Diagnostics;
        sb.AppendLine($"Network category: {d.NetworkCategory}, firewall: {d.Firewall}, self-reachable: {d.SelfReachable}");
        sb.AppendLine($"Paired devices: {_share.Sessions.List().Count}");
        return sb.ToString();
    }

    void Mail(string subjectKey, bool includeDiagnostics)
    {
        if (!HasSupportEmail)
        {
            SupportMessage = Loc["Support.NoEmail"];
            return;
        }
        var body = includeDiagnostics ? "\n\n---\n" + DiagnosticReport() : "";
        Shell.OpenUri($"mailto:{V.SupportEmail}?subject={Uri.EscapeDataString("AirBridge: " + Loc[subjectKey])}&body={Uri.EscapeDataString(body)}");
    }

    [RelayCommand] void SendFeedback() => Mail("Support.Feedback", false);
    [RelayCommand] void ReportBug() => Mail("Support.Bug", true);
    [RelayCommand] void SuggestFeature() => Mail("Support.Feature", false);

    public string CreatorWebsiteText => new Uri(AppSettings.CreatorWebsite).Host;

    [RelayCommand]
    void OpenCreatorWebsite() => Shell.OpenUri(AppSettings.CreatorWebsite);

    [RelayCommand]
    void OpenWebsite()
    {
        if (HasWebsite) Shell.OpenUri(V.ProjectWebsite!);
        else SupportMessage = Loc["Support.NoWebsite"];
    }

    [RelayCommand]
    void CheckForUpdates()
    {
        // AirBridge has no built-in update server. If the owner configured a project website, open it
        // so the latest release can be checked there; otherwise say so honestly.
        if (HasWebsite)
        {
            Shell.OpenUri(V.ProjectWebsite!);
            SupportMessage = Loc.F("Support.UpdatesWebsite", AppVersion);
        }
        else SupportMessage = Loc.F("Support.UpdatesNone", AppVersion);
    }

    [RelayCommand]
    void CopyDiagnostics()
    {
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(DiagnosticReport());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        SupportMessage = Loc["Support.Copied"];
    }

    [RelayCommand] void OpenLogs() => Shell.OpenFolder(SettingsService.LogDir);
    [RelayCommand] void OpenDataFolder() => Shell.OpenFolder(SettingsService.DataDir);
}
