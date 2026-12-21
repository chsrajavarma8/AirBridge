using System.Net;
using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.Logging;
using QRCoder;
using Serilog;
using Serilog.Extensions.Logging;

namespace AirBridge.Host;

/// <summary>
/// AirBridge in a terminal (macOS, Linux, Windows). Same engine and security as the Windows app:
/// LAN-only server, key-exchange pairing with a 6-digit comparison code, end-to-end encryption,
/// SHA-256 verification. Nothing runs with elevated rights and no system setting is changed;
/// firewall commands are only printed for you to run yourself.
/// </summary>
public static class Program
{
    static HostConfig _config = null!;
    static AirBridgeServer _server = null!;
    static SessionStore _sessions = null!;
    static PairingManager _pairing = null!;
    static TransferManager _transfers = null!;
    static NetworkMonitor _network = null!;
    static readonly Lock Out = new();
    static readonly HashSet<string> Announced = [];
    static readonly HashSet<string> AnnouncedConnections = [];
    static bool _showQr = true;

    public static async Task<int> Main(string[] args)
    {
        string? dataDir = null;
        int? port = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                case "--version" or "-v":
                    Console.WriteLine($"AirBridge {new HostConfig(dataDir).AppVersion}");
                    return 0;
                case "--data-dir" when i + 1 < args.Length: dataDir = args[++i]; break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p) && p is > 1023 and < 65536: port = p; i++; break;
                case "--no-qr": _showQr = false; break;
                default:
                    Console.Error.WriteLine($"Unknown option: {args[i]}  (try --help)");
                    return 2;
            }
        }

        _config = new HostConfig(dataDir);
        if (port is { } pp) _config.Value.Port = pp;
        Directory.CreateDirectory(_config.LogDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.File(new ScrubbingFormatter(), Path.Combine(_config.LogDir, "airbridge-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7, fileSizeLimitBytes: 10 * 1024 * 1024, rollOnFileSizeLimit: true)
            .CreateLogger();
        using var loggers = new SerilogLoggerFactory(Log.Logger, dispose: false);

        _sessions = new SessionStore(_config.SessionsFile, () => _config.TrustDays, _config.Protection);
        _pairing = new PairingManager();
        _transfers = new TransferManager(_config, loggers.CreateLogger("AirBridge.Transfers"))
        {
            // Never overwrite silently: with "Ask" there is no one to ask here, so keep both.
            ConflictResolver = _ => Task.FromResult(ConflictChoice.KeepBoth),
        };
        _network = new NetworkMonitor();
        _server = new AirBridgeServer(_config, _sessions, _pairing, _transfers, _network, loggers);
        Wire();

        _sessions.Prune();
        _network.Start();
        await Task.Delay(300);
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Say($"AirBridge {_config.AppVersion} – files are saved to {_config.DownloadDir}");
        if (!await StartAsync()) return 1;
        PrintFirewallHelp(brief: true);
        Say("Type 'help' for commands. Press Ctrl+C to stop sharing and quit.");

        var quit = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.TrySetResult();
        _ = Task.Run(() => CommandLoop(quit));
        await quit.Task;

        Say("Stopping sharing…");
        await _server.StopSharingAsync();
        await _server.DisposeAsync();
        _sessions.Flush();
        _pairing.Dispose();
        _transfers.Dispose();
        _network.Dispose();
        await Log.CloseAndFlushAsync();
        return 0;
    }

    static void PrintUsage() => Console.WriteLine("""
        AirBridge – secure file sharing with your phone over local Wi-Fi.

        Usage: airbridge [--port N] [--data-dir PATH] [--no-qr]

          --port N        Port to listen on (default 8765, or the saved setting)
          --data-dir PATH Where settings and paired devices are kept
          --no-qr         Don't draw the QR code in the terminal
          --version       Show the version

        Open the printed address in Safari on your iPhone (or scan the QR code), then compare
        the 6-digit code on both screens and confirm here with 'confirm 1'.
        """);

    static void Say(string text)
    {
        lock (Out) Console.WriteLine(text);
    }

    // ------------------------------------------------------------------ server

    static async Task<bool> StartAsync()
    {
        try
        {
            _config.HttpsCertificate = _config.Value.UseHttps
                ? LocalCertificate.LoadOrCreate(_config.DataDir, _config.Protection, _network.State.Interfaces.Select(i => i.Address))
                : null;
            await _server.StartAsync(_config.Value.Port);
        }
        catch (Exception e)
        {
            Say($"Could not start sharing: {e.Message}");
            if (e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) || e is IOException)
                Say($"Port {_config.Value.Port} is in use. Start with another port, e.g.: airbridge --port 8766");
            return false;
        }
        PrintAddress();
        return true;
    }

    static void PrintAddress()
    {
        var iface = _network.State.Primary;
        var url = _server.UrlFor(iface?.Address);
        if (url is null)
        {
            Say("No private Wi-Fi or LAN address found. Connect to the same Wi-Fi as your phone.");
            return;
        }
        lock (Out)
        {
            Console.WriteLine();
            Console.WriteLine($"  Open on your phone:  {url}");
            if (_network.State.Interfaces.Count > 1)
                Console.WriteLine($"  (other addresses: {string.Join(", ", _network.State.Interfaces.Skip(1).Select(i => _server.UrlFor(i.Address)))})");
            if (_config.HttpsCertificate is { } c)
                Console.WriteLine($"  HTTPS certificate fingerprint (SHA-256):\n    {LocalCertificate.Fingerprint(c)}");
            if (_showQr)
            {
                using var gen = new QRCodeGenerator();
                using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
                Console.WriteLine();
                Console.WriteLine(new AsciiQRCode(data).GetGraphicSmall());
            }
            Console.WriteLine($"  Encryption: {(_config.RequireEncryption ? "required (on)" : "phone decides")}");
            if (_network.State.VpnActive)
                Console.WriteLine("  Note: a VPN seems to be active. If the phone can't connect, pause it or allow local network access.");
            Console.WriteLine();
        }
    }

    static void Wire()
    {
        _pairing.Changed += () =>
        {
            foreach (var p in _pairing.List())
            {
                if (p.Status != PairingStatus.Pending || p.Code is null || !Announced.Add(p.Id + p.Code)) continue;
                var n = PendingIndex(p.Id);
                Say($"\n  {p.DeviceName} ({p.Platform}, {p.Ip}) wants to pair.\n  Code: {p.Code[..3]} {p.Code[3..]}\n" +
                    $"  If the phone shows the same code, type: confirm {n}    (or: reject {n})\n");
            }
        };
        _pairing.Paired += (info, _) => Say($"  Paired with {info.DeviceName}. Files you send now go to this device.");
        _server.Channels.Changed += () =>
        {
            foreach (var c in _server.Channels.AwaitingApproval().Where(c => AnnouncedConnections.Add(c.Sid)))
                Say($"\n  {_sessions.Get(c.DeviceId)?.Name ?? "A paired device"} ({c.Ip}) wants to connect. Type: allow {ConnectionIndex(c.Sid)}  (or: deny {ConnectionIndex(c.Sid)})\n");
        };
        _transfers.Offered += items =>
        {
            if (items.Count == 0 || items[0].Direction != TransferDirection.ToDesktop || items[0].Status != TransferStatus.Waiting) return;
            var n = OfferIndex(items[0].BatchId);
            var size = TransferManager.FormatBytes(items.Sum(i => i.Size));
            Say($"\n  {items[0].DeviceName} wants to send {items.Count} file(s), {size}{(items.All(i => i.Encrypted) ? ", encrypted" : ", NOT encrypted")}:\n" +
                string.Join("\n", items.Take(5).Select(i => "    " + i.Name)) + (items.Count > 5 ? $"\n    … and {items.Count - 5} more" : "") +
                $"\n  Type: accept {n}   (or: decline {n})\n");
        };
        _transfers.Finished += t =>
        {
            var lockText = t.Encrypted ? "encrypted" : "not encrypted";
            Say(t.Status switch
            {
                TransferStatus.Completed when t.Direction == TransferDirection.ToDesktop => $"  Saved {t.Name} ({TransferManager.FormatBytes(t.Size)}, {lockText}, SHA-256 verified)",
                TransferStatus.Completed => $"  Sent {t.Name} ({lockText}, SHA-256 verified)",
                TransferStatus.Failed => $"  {t.Name}: failed – {t.Message}",
                _ => $"  {t.Name}: {t.Status.ToString().ToLowerInvariant()}",
            });
        };
        _network.Changed += (_, primaryChanged) =>
        {
            if (primaryChanged && _server.Running) { Say("  Network changed."); PrintAddress(); }
        };
    }

    // Short numbers for the items the user acts on.
    static readonly List<string> PendingIds = [], OfferIds = [], ConnectionIds = [];
    static int Index(List<string> list, string id)
    {
        lock (list)
        {
            var i = list.IndexOf(id);
            if (i < 0) { list.Add(id); i = list.Count - 1; }
            return i + 1;
        }
    }
    static int PendingIndex(string id) => Index(PendingIds, id);
    static int OfferIndex(string batch) => Index(OfferIds, batch);
    static int ConnectionIndex(string sid) => Index(ConnectionIds, sid);
    static string? ById(List<string> list, string arg)
    {
        lock (list) return int.TryParse(arg, out var n) && n >= 1 && n <= list.Count ? list[n - 1] : null;
    }

    // ------------------------------------------------------------------ commands

    static void CommandLoop(TaskCompletionSource quit)
    {
        while (!quit.Task.IsCompleted)
        {
            var line = Console.ReadLine();
            if (line is null)
            {
                // End of piped input (e.g. started as a service): keep sharing until stopped by a signal.
                // At an interactive terminal, Ctrl+D / Ctrl+Z means quit.
                if (!Console.IsInputRedirected) quit.TrySetResult();
                return;
            }
            var parts = SplitArgs(line.Trim());
            if (parts.Count == 0) continue;
            try { Run(parts, quit).GetAwaiter().GetResult(); }
            catch (Exception e) { Say($"  {e.Message}"); }
        }
    }

    static async Task Run(List<string> a, TaskCompletionSource quit)
    {
        string Arg(int i) => i < a.Count ? a[i] : "";
        switch (a[0].ToLowerInvariant())
        {
            case "help" or "?":
                Say("""
                      status                  address, encryption and devices
                      confirm N / reject N    answer pairing request N (compare the 6 digits first!)
                      allow N / deny N        answer connection request N (when "confirm every connection" is on)
                      accept N / decline N    answer incoming files N
                      send D FILE...          send files to paired device number D (see 'devices')
                      transfers               transfers in progress;  cancel ID  to stop one
                      devices                 paired devices;  forget N  /  forget all
                      pairing on|off          allow or refuse new devices
                      encrypt on|off          require end-to-end encryption (default on)
                      confirm-every on|off    ask before every connection
                      https on|off            serve the phone page over HTTPS (self-signed)
                      quicksave on|off        save incoming files without asking
                      folder PATH             where received files are saved
                      firewall                show firewall commands for this system
                      stop / start            stop sharing (ends all connections and transfers) / start again
                      quit                    stop sharing and exit
                    """);
                break;
            case "status":
                PrintAddress();
                Say($"  Paired devices: {_sessions.List().Count}, connected: {_server.Devices().Count(d => d.Connected)}, pairing {(_config.PairingEnabled ? "on" : "off")}");
                break;
            case "confirm" when ById(PendingIds, Arg(1)) is { } id:
                if (_pairing.Get(id)?.Code is not { } code) { Say("  That request is no longer pending."); break; }
                Say(_pairing.ConfirmDesktop(id, code).Ok ? "  Confirmed here. Confirm on the phone too." : "  That request is no longer pending.");
                break;
            case "reject" when ById(PendingIds, Arg(1)) is { } id:
                _pairing.Reject(id);
                Say("  Rejected.");
                break;
            case "allow" when ById(ConnectionIds, Arg(1)) is { } sid:
                if (_server.Channels.Approve(sid) && _server.Channels.Get(sid) is { } s) _server.Hub.NotifyApproved(s);
                Say("  Allowed.");
                break;
            case "deny" when ById(ConnectionIds, Arg(1)) is { } sid:
                _server.Channels.Deny(sid);
                Say("  Denied.");
                break;
            case "accept" or "decline" when ById(OfferIds, Arg(1)) is { } batch:
                foreach (var t in _transfers.List().Where(t => t.BatchId == batch && t.Status == TransferStatus.Waiting))
                    if (a[0] == "accept") _transfers.AcceptIncoming(t.Id); else _transfers.RejectIncoming(t.Id);
                Say(a[0] == "accept" ? "  Accepted." : "  Declined.");
                break;
            case "devices":
                var devices = _server.Devices();
                if (devices.Count == 0) Say("  No paired devices.");
                for (var i = 0; i < devices.Count; i++)
                {
                    var d = devices[i];
                    static string When(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("g");
                    Say($"  {i + 1}. {d.Name} ({d.Platform}) {(d.Connected ? "connected" : "offline")} – paired {When(d.PairedAt)}, last seen {When(d.LastSeen)}, pair again after {When(d.ExpiresAt)}");
                }
                break;
            case "forget" when Arg(1) == "all":
                _sessions.RevokeAll();
                Say("  All devices forgotten. They must pair again.");
                break;
            case "forget" when int.TryParse(Arg(1), out var fn) && fn >= 1 && fn <= _server.Devices().Count:
                _sessions.Revoke(_server.Devices()[fn - 1].Id);
                Say("  Forgotten. That device must pair again.");
                break;
            case "send" when int.TryParse(Arg(1), out var dn) && dn >= 1 && dn <= _server.Devices().Count && a.Count > 2:
                Send(_server.Devices()[dn - 1].Id, a.Skip(2).ToList());
                break;
            case "transfers":
                var live = _transfers.List().Where(t => !t.Status.IsFinished()).ToList();
                if (live.Count == 0) Say("  No transfers in progress.");
                foreach (var t in live)
                    Say($"  {t.Id[..8]}  {(t.Direction == TransferDirection.ToDesktop ? "from" : "to")} {t.DeviceName}  {t.Name}  {t.Status.ToString().ToLowerInvariant()} " +
                        $"{TransferManager.FormatBytes(t.Bytes)}/{TransferManager.FormatBytes(t.Size)}{(t.Encrypted ? "  [encrypted]" : "")}");
                break;
            case "cancel" when Arg(1).Length >= 4:
                var match = _transfers.List().FirstOrDefault(t => t.Id.StartsWith(Arg(1), StringComparison.OrdinalIgnoreCase));
                if (match is null) Say("  No such transfer.");
                else { _transfers.Cancel(match.Id, byDesktop: true); Say("  Cancelled."); }
                break;
            case "pairing" when Arg(1) is "on" or "off":
                _config.PairingEnabled = Arg(1) == "on";
                if (!_config.PairingEnabled) _pairing.ClearAll();
                Say($"  Pairing new devices is {Arg(1)}.");
                break;
            case "encrypt" when Arg(1) == "on":
                Set(s => s.RequireEncryption = true);
                Say("  Encryption is required.");
                break;
            case "encrypt" when Arg(1) == "off":
                Say("  Without encryption, anyone on this Wi-Fi who can watch the traffic could see and copy your files.");
                Console.Write("  Type 'yes' to turn encryption off: ");
                if (Console.ReadLine()?.Trim() == "yes") { Set(s => s.RequireEncryption = false); Say("  Encryption is no longer required (phones still encrypt unless their switch is off)."); }
                else Say("  Unchanged.");
                break;
            case "confirm-every" when Arg(1) is "on" or "off":
                Set(s => s.ConfirmEveryConnection = Arg(1) == "on");
                Say($"  Confirm every connection: {Arg(1)}.");
                break;
            case "quicksave" when Arg(1) is "on" or "off":
                Set(s => s.QuickSave = Arg(1) == "on");
                Say($"  Quick Save: {Arg(1)}.");
                break;
            case "https" when Arg(1) is "on" or "off":
                Set(s => s.UseHttps = Arg(1) == "on");
                if (_server.Running) { await _server.StopAsync(); await StartAsync(); }
                if (Arg(1) == "on") Say("  Safari will warn about the certificate: check that its SHA-256 fingerprint matches the one above before continuing.");
                break;
            case "folder" when a.Count > 1:
                var dir = Path.GetFullPath(string.Join(' ', a.Skip(1)));
                Directory.CreateDirectory(dir);
                Set(s => s.DownloadDir = dir);
                Say($"  Received files go to {dir}");
                break;
            case "firewall":
                PrintFirewallHelp(brief: false);
                break;
            case "stop":
                await _server.StopSharingAsync();
                Say("  Sharing stopped: all connections ended and transfers cancelled. Type 'start' to share again.");
                break;
            case "start":
                if (_server.Running) Say("  Already sharing.");
                else await StartAsync();
                break;
            case "quit" or "exit":
                quit.TrySetResult();
                break;
            default:
                Say("  Unknown command or missing number. Type 'help'.");
                break;
        }
    }

    static void Set(Action<HostSettings> change)
    {
        change(_config.Value);
        _config.Save();
    }

    static void Send(string deviceId, List<string> paths)
    {
        var device = _sessions.Get(deviceId) ?? throw new InvalidOperationException("That device is no longer paired.");
        var files = new List<(string Path, string? RelativePath)>();
        foreach (var p in paths.Select(Path.GetFullPath))
        {
            if (File.Exists(p)) files.Add((p, null));
            else if (Directory.Exists(p))
            {
                var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) ?? p;
                foreach (var f in Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(5000))
                    files.Add((f, Path.GetRelativePath(root, f).Replace('\\', '/')));
            }
            else Say($"  Not found: {p}");
        }
        if (files.Count == 0) return;
        var encrypted = _server.WantsEncryption(deviceId);
        if (encrypted && files.FirstOrDefault(f => new FileInfo(f.Path).Length > _config.InPageDownloadLimit) is { Path: not null } big)
        {
            Say($"  {Path.GetFileName(big.Path)} is larger than {_config.Value.InPageLimitMb} MB; encrypted files are decrypted inside the phone's browser, which can't hold files that large.");
            return;
        }
        _transfers.OfferToDevice(device, files, encrypted);
        Say($"  Offered {files.Count} file(s){(encrypted ? " (encrypted)" : "")}. Accept on the phone.");
    }

    static List<string> SplitArgs(string line)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
                continue;
            }
            cur.Append(ch);
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    // ------------------------------------------------------------------ firewall guidance (printed only, never run)

    static string SubnetCidr(LanInterface i)
    {
        var a = IPAddress.Parse(i.Address).GetAddressBytes();
        var m = IPAddress.Parse(i.Netmask).GetAddressBytes();
        var net = new byte[4];
        for (var k = 0; k < 4; k++) net[k] = (byte)(a[k] & m[k]);
        var bits = m.Sum(b => System.Numerics.BitOperations.PopCount(b));
        return $"{new IPAddress(net)}/{bits}";
    }

    static void PrintFirewallHelp(bool brief)
    {
        var port = _server.Port ?? _config.Value.Port;
        var subnet = _network.State.Primary is { } p ? SubnetCidr(p) : "192.168.1.0/24";
        if (OperatingSystem.IsLinux())
        {
            var ufwActive = File.Exists("/etc/ufw/ufw.conf") && File.ReadAllLines("/etc/ufw/ufw.conf").Any(l => l.Trim().Equals("ENABLED=yes", StringComparison.OrdinalIgnoreCase));
            if (brief && !ufwActive) return;
            Say(ufwActive ? "  The ufw firewall is enabled. To let phones on your Wi-Fi connect, run this yourself:" : "  If you use ufw, allow phones on your Wi-Fi with:");
            Say($"    sudo ufw allow from {subnet} to any port {port} proto tcp");
            Say($"  To remove that rule later:\n    sudo ufw delete allow from {subnet} to any port {port} proto tcp");
            if (!brief && File.Exists("/usr/bin/firewall-cmd"))
                Say($"  With firewalld instead:\n    sudo firewall-cmd --add-rich-rule='rule family=\"ipv4\" source address=\"{subnet}\" port port=\"{port}\" protocol=\"tcp\" accept'");
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (brief) { Say("  macOS may ask to allow incoming connections and local network access – allow both. Type 'firewall' for details."); return; }
            var exe = Environment.ProcessPath ?? "/Applications/AirBridge/airbridge";
            Say("  macOS Application Firewall – check its state:");
            Say("    /usr/libexec/ApplicationFirewall/socketfilterfw --getglobalstate");
            Say("  If it is on, allow AirBridge (run these yourself):");
            Say($"    sudo /usr/libexec/ApplicationFirewall/socketfilterfw --add \"{exe}\"");
            Say($"    sudo /usr/libexec/ApplicationFirewall/socketfilterfw --unblockapp \"{exe}\"");
            Say("  Also allow Local Network access for your terminal app in System Settings › Privacy & Security › Local Network.");
        }
        else if (!brief)
        {
            Say("  Windows: allow AirBridge for Private networks when Windows asks. Never allow Public networks.");
        }
    }
}
