using System.Net;
using AirBridge.Host;
using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;

namespace AirBridge.Gui;

/// <summary>The sharing engine: the same server, pairing, encryption and transfers as every other AirBridge app.</summary>
public sealed class Engine : IAsyncDisposable
{
    public HostConfig Config { get; }
    public SessionStore Sessions { get; }
    public PairingManager Pairing { get; }
    public TransferManager Transfers { get; }
    public NetworkMonitor Network { get; }
    public AirBridgeServer Server { get; }
    readonly SerilogLoggerFactory _loggers;

    /// <summary>Raised (on any thread) whenever something visible may have changed.</summary>
    public event Action? Changed;

    public string? StartError { get; private set; }

    public Engine(string? dataDir)
    {
        Config = new HostConfig(dataDir);
        Directory.CreateDirectory(Config.LogDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.File(new ScrubbingFormatter(), Path.Combine(Config.LogDir, "airbridge-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7, fileSizeLimitBytes: 10 * 1024 * 1024, rollOnFileSizeLimit: true)
            .CreateLogger();
        _loggers = new SerilogLoggerFactory(Log.Logger, dispose: false);
        Sessions = new SessionStore(Config.SessionsFile, () => Config.TrustDays, Config.Protection);
        Pairing = new PairingManager();
        Transfers = new TransferManager(Config, _loggers.CreateLogger("AirBridge.Transfers"));
        Network = new NetworkMonitor();
        Server = new AirBridgeServer(Config, Sessions, Pairing, Transfers, Network, _loggers);

        Pairing.Changed += Raise;
        Server.Channels.Changed += Raise;
        Transfers.Changed += _ => Raise();
        Sessions.Changed += Raise;
        Network.Changed += (_, _) => Raise();
        Sessions.Prune();
        Network.Start();
    }

    void Raise() => Changed?.Invoke();

    public async Task<bool> StartAsync()
    {
        try
        {
            Config.HttpsCertificate = Config.Value.UseHttps
                ? LocalCertificate.LoadOrCreate(Config.DataDir, Config.Protection, Network.State.Interfaces.Select(i => i.Address))
                : null;
            await Server.StartAsync(Config.Value.Port);
            StartError = null;
            return true;
        }
        catch (Exception e)
        {
            StartError = e is IOException || e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                ? $"Port {Config.Value.Port} is in use by another program. Change the port in Settings."
                : "Sharing could not start: " + e.Message;
            return false;
        }
        finally { Raise(); }
    }

    public async Task StopSharingAsync()
    {
        await Server.StopSharingAsync();
        Raise();
    }

    public async Task RestartAsync()
    {
        if (Server.Running) await Server.StopAsync();
        await StartAsync();
    }

    public void Save(Action<HostSettings> change)
    {
        change(Config.Value);
        Config.Save();
        Server.BroadcastState();
        Raise();
    }

    public string? Url => Server.UrlFor(Network.State.Primary?.Address);

    public string? Fingerprint => Config.HttpsCertificate is { } c ? LocalCertificate.Fingerprint(c) : null;

    public void ConfirmPairing(string id)
    {
        if (Pairing.Get(id)?.Code is { } code) Pairing.ConfirmDesktop(id, code);
    }

    public void ApproveConnection(string sid)
    {
        if (Server.Channels.Approve(sid) && Server.Channels.Get(sid) is { } s) Server.Hub.NotifyApproved(s);
    }

    /// <summary>Offers files to a paired phone. Returns a message for the user, or null on success.</summary>
    public string? Send(string deviceId, IEnumerable<string> paths)
    {
        var device = Sessions.Get(deviceId);
        if (device is null) return "That device is no longer paired.";
        var files = new List<(string Path, string? RelativePath)>();
        foreach (var p in paths)
        {
            if (File.Exists(p)) files.Add((p, null));
            else if (Directory.Exists(p))
            {
                var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) ?? p;
                foreach (var f in Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(5000))
                    files.Add((f, Path.GetRelativePath(root, f).Replace('\\', '/')));
            }
        }
        if (files.Count == 0) return "Nothing to send.";
        var encrypted = Server.WantsEncryption(deviceId);
        if (encrypted && files.FirstOrDefault(f => new FileInfo(f.Path).Length > Config.InPageDownloadLimit) is { Path: not null } big)
            return $"{Path.GetFileName(big.Path)} is larger than {Config.Value.InPageLimitMb} MB. Encrypted files are unlocked inside the phone's browser, " +
                   "which can't hold files that large. You can raise the limit in Settings, or send it from the phone instead.";
        Transfers.OfferToDevice(device, files, encrypted);
        return null;
    }

    public long LogsSize() =>
        Directory.Exists(Config.LogDir) ? new DirectoryInfo(Config.LogDir).EnumerateFiles().Sum(f => f.Length) : 0;

    public void DeleteLogs()
    {
        if (!Directory.Exists(Config.LogDir)) return;
        foreach (var f in new DirectoryInfo(Config.LogDir).EnumerateFiles())
            try { f.Delete(); } catch (IOException) { /* the current log is in use */ }
    }

    static string SubnetCidr(LanInterface i)
    {
        var a = IPAddress.Parse(i.Address).GetAddressBytes();
        var m = IPAddress.Parse(i.Netmask).GetAddressBytes();
        var net = new byte[4];
        for (var k = 0; k < 4; k++) net[k] = (byte)(a[k] & m[k]);
        return $"{new IPAddress(net)}/{m.Sum(b => System.Numerics.BitOperations.PopCount(b))}";
    }

    /// <summary>Firewall help for this system: (explanation, commands to run yourself). Null when nothing is needed.</summary>
    public (string Text, string[] Commands)? FirewallHelp()
    {
        var port = Server.Port ?? Config.Value.Port;
        var subnet = Network.State.Primary is { } p ? SubnetCidr(p) : "192.168.1.0/24";
        if (OperatingSystem.IsLinux())
        {
            var ufwActive = File.Exists("/etc/ufw/ufw.conf") &&
                File.ReadAllLines("/etc/ufw/ufw.conf").Any(l => l.Trim().Equals("ENABLED=yes", StringComparison.OrdinalIgnoreCase));
            if (!ufwActive) return null;
            return ("The ufw firewall is on. To let phones on your Wi-Fi connect, run this in a terminal (AirBridge never runs it for you). " +
                    "The second command removes the rule again.",
                [$"sudo ufw allow from {subnet} to any port {port} proto tcp", $"sudo ufw delete allow from {subnet} to any port {port} proto tcp"]);
        }
        if (OperatingSystem.IsMacOS())
        {
            var app = Environment.ProcessPath ?? "/Applications/AirBridge.app/Contents/MacOS/AirBridge";
            var bundle = app.Contains(".app/") ? app[..(app.IndexOf(".app/", StringComparison.Ordinal) + 4)] : app;
            return ("If macOS asks whether AirBridge may accept incoming connections or find devices on your local network, choose Allow. " +
                    "If the macOS firewall still blocks it, run these in Terminal:",
                ["/usr/libexec/ApplicationFirewall/socketfilterfw --getglobalstate",
                 $"sudo /usr/libexec/ApplicationFirewall/socketfilterfw --add \"{bundle}\"",
                 $"sudo /usr/libexec/ApplicationFirewall/socketfilterfw --unblockapp \"{bundle}\""]);
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await Server.StopSharingAsync();
        await Server.DisposeAsync();
        Sessions.Flush();
        Pairing.Dispose();
        Transfers.Dispose();
        Network.Dispose();
        _loggers.Dispose();
        await Log.CloseAndFlushAsync();
    }
}
