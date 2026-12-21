using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.Logging;

namespace AirBridge.Desktop.Services;

/// <summary>
/// Owns the LAN server and its engine (pairing, sessions, transfers, network monitor) and
/// exposes the operations the UI and tray need. Events fire on background threads.
/// </summary>
public sealed class ShareService : IAsyncDisposable
{
    readonly SettingsService _settings;
    readonly ILogger _log;
    DiagnosticsInfo _diagnostics = DiagnosticsInfo.Empty;
    bool _diagnosticsRunning;

    public SessionStore Sessions { get; }
    public PairingManager Pairing { get; }
    public TransferManager Transfers { get; }
    public NetworkMonitor Network { get; }
    public AirBridgeServer Server { get; }

    /// <summary>Anything changed: network, server, devices, pairing or transfers.</summary>
    public event Action? Changed;

    public ShareService(SettingsService settings, ILoggerFactory loggers)
    {
        _settings = settings;
        _log = loggers.CreateLogger("AirBridge");
        Sessions = new SessionStore(SettingsService.SessionsFile, () => settings.TrustDays, SettingsService.Protection);
        Pairing = new PairingManager();
        Transfers = new TransferManager(settings, loggers.CreateLogger("AirBridge.Transfers"));
        Network = new NetworkMonitor();
        Server = new AirBridgeServer(settings, Sessions, Pairing, Transfers, Network, loggers);
        Server.Changed += Raise;
        Network.Changed += (state, primaryChanged) =>
        {
            Raise();
            if (primaryChanged) _ = RunDiagnosticsAsync();
        };
        settings.PairingEnabled = settings.Value.AutoEnablePairing;
    }

    void Raise() => Changed?.Invoke();

    public DiagnosticsInfo Diagnostics => _diagnostics;
    public bool DiagnosticsRunning => _diagnosticsRunning;

    public bool PairingEnabled
    {
        get => _settings.PairingEnabled;
        set
        {
            _settings.PairingEnabled = value;
            if (!value) Pairing.ClearAll();
            Raise();
        }
    }

    /// <summary>The interface shown in the QR code: the user's choice if still present, else the best guess.</summary>
    public LanInterface? SelectedInterface
    {
        get
        {
            var all = Network.State.Interfaces;
            return all.FirstOrDefault(i => i.Name == _settings.Value.PreferredInterface) ?? (all.Count > 0 ? all[0] : null);
        }
    }

    public string? Url => Server.Running ? Server.UrlFor(SelectedInterface?.Address) : null;

    public IReadOnlyList<DeviceInfo> Devices => Server.Devices();

    public void Start()
    {
        Sessions.Prune();
        Network.Start();
        if (_settings.Value.AutoStartServer) _ = StartServerAsync();
        _ = RunDiagnosticsAsync();
    }

    /// <summary>Loads (or creates) the HTTPS certificate when HTTPS is on; clears it otherwise.</summary>
    void PrepareCertificate()
    {
        if (!_settings.Value.UseHttps)
        {
            _settings.HttpsCertificate = null;
            return;
        }
        _settings.HttpsCertificate = LocalCertificate.LoadOrCreate(SettingsService.DataDir, SettingsService.Protection,
            Network.State.Interfaces.Select(i => i.Address));
    }

    public string? CertificateFingerprint => _settings.HttpsCertificate is { } c ? LocalCertificate.Fingerprint(c) : null;

    public async Task<bool> StartServerAsync()
    {
        try
        {
            PrepareCertificate();
            await Server.StartAsync(_settings.Value.Port);
            _ = RunDiagnosticsAsync();
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not start the server");
            return false;
        }
        finally { Raise(); }
    }

    public async Task StopServerAsync()
    {
        await Server.StopAsync();
        Raise();
    }

    public async Task<bool> RestartServerAsync(int? port = null)
    {
        try
        {
            PrepareCertificate();
            await Server.RestartAsync(port ?? _settings.Value.Port);
            _ = RunDiagnosticsAsync();
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not restart the server");
            return false;
        }
        finally { Raise(); }
    }

    public void RefreshNetwork()
    {
        Network.Refresh();
        _ = RunDiagnosticsAsync();
    }

    public async Task RunDiagnosticsAsync()
    {
        if (_diagnosticsRunning) return;
        _diagnosticsRunning = true;
        Raise();
        try
        {
            var iface = SelectedInterface;
            var category = await NetworkDiagnostics.ReadNetworkCategoryAsync(iface?.Name);
            var firewall = await NetworkDiagnostics.ReadFirewallAsync(Environment.ProcessPath ?? "", category);
            var reachable = await NetworkDiagnostics.CheckSelfReachableAsync(Url);
            _diagnostics = new DiagnosticsInfo(DateTimeOffset.Now, firewall, category, reachable);
        }
        catch (Exception e) { _log.LogWarning(e, "Diagnostics failed"); }
        finally
        {
            _diagnosticsRunning = false;
            Raise();
        }
    }

    /// <summary>Adds the inbound firewall rule (shows the Windows elevation prompt).</summary>
    public async Task<bool> AllowThroughFirewallAsync()
    {
        try
        {
            // Private networks and the local subnet only – never Public (see NetworkDiagnostics).
            await NetworkDiagnostics.AddFirewallRuleAsync(Environment.ProcessPath ?? "");
            await RunDiagnosticsAsync();
            return _diagnostics.Firewall == FirewallState.Present;
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Firewall rule not added");
            return false;
        }
    }

    /// <summary>Offers files (and folder contents, keeping their structure) to a paired device.</summary>
    public IReadOnlyList<TransferInfo> SendFiles(string deviceId, IEnumerable<string> paths)
    {
        var device = Sessions.Get(deviceId) ?? throw new InvalidOperationException("This device is no longer paired.");
        var list = new List<(string Path, string? RelativePath)>();
        foreach (var p in paths)
        {
            if (File.Exists(p)) list.Add((p, null));
            else if (Directory.Exists(p))
            {
                var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) ?? p;
                foreach (var f in EnumerateFilesSafe(p))
                    list.Add((f, Path.GetRelativePath(root, f).Replace('\\', '/')));
            }
        }
        if (list.Count == 0) return [];
        var encrypted = Server.WantsEncryption(deviceId);
        if (encrypted)
        {
            // Encrypted files are decrypted inside the phone's browser, which must hold the whole file.
            var limit = _settings.InPageDownloadLimit;
            var tooBig = list.FirstOrDefault(f => SafeLength(f.Path) > limit);
            if (tooBig.Path is not null) throw new FileTooLargeForEncryptionException(Path.GetFileName(tooBig.Path), limit);
        }
        return Transfers.OfferToDevice(device, list, encrypted);
    }

    static long SafeLength(string p)
    {
        try { return new FileInfo(p).Length; } catch { return 0; }
    }

    static IEnumerable<string> EnumerateFilesSafe(string dir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        return Directory.EnumerateFiles(dir, "*", opts).Take(5000);
    }

    public void Disconnect(string deviceId)
    {
        Sessions.Revoke(deviceId); // also ends that device's transfers and closes its socket
        Raise();
    }

    /// <summary>Forgets every paired phone (each must pair again) and ends all their transfers.</summary>
    public void ForgetAllDevices()
    {
        Sessions.RevokeAll();
        Raise();
    }

    /// <summary>
    /// Stop Sharing: one action that cancels every transfer, ends every connection (wiping its keys),
    /// clears pairing requests and stops the server. Paired phones stay paired.
    /// </summary>
    public async Task StopSharingAsync()
    {
        await Server.StopSharingAsync();
        Raise();
    }

    public void ApproveConnection(string sid)
    {
        if (Server.Channels.Approve(sid) && Server.Channels.Get(sid) is { } s) Server.Hub.NotifyApproved(s);
        Raise();
    }

    public void DenyConnection(string sid)
    {
        Server.Channels.Deny(sid);
        Raise();
    }

    public async ValueTask DisposeAsync()
    {
        try { await Server.DisposeAsync(); } catch (Exception e) { _log.LogWarning(e, "Server shutdown"); }
        Sessions.Flush();
        Pairing.Dispose();
        Transfers.Dispose();
        Network.Dispose();
    }
}

public sealed class FileTooLargeForEncryptionException(string name, long limit)
    : InvalidOperationException($"{name} is larger than {limit / (1024 * 1024)} MB")
{
    public string FileName { get; } = name;
    public long Limit { get; } = limit;
}
