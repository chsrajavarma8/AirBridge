using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace AirBridge.Server.Networking;

public enum InterfaceKind { Wifi, Ethernet, Other, Virtual }

public sealed record LanInterface(string Name, string Description, string Address, string Netmask, InterfaceKind Kind)
{
    public string Cidr => $"{Address}/{LanAddress.PrefixLength(Netmask)}";
}

public sealed record NetworkState(IReadOnlyList<LanInterface> Interfaces, string? Ssid, bool? WifiConnected, bool VpnActive = false)
{
    public LanInterface? Primary => Interfaces.Count > 0 ? Interfaces[0] : null;
    public static readonly NetworkState Empty = new([], null, null);
}

/// <summary>
/// Detects private IPv4 interfaces (best candidate first) and the Wi-Fi SSID,
/// and raises <see cref="Changed"/> on IP changes, Wi-Fi drops or network switches.
/// </summary>
public sealed partial class NetworkMonitor : IDisposable
{
    [GeneratedRegex("(vethernet|virtualbox|vmware|hyper-v|wsl|docker|vbox|loopback|tailscale|zerotier|hamachi|vpn|tap-|tun|npcap|bluetooth|nordlynx|wireguard|wintun)", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualHints();

    /// <summary>Adapters that belong to VPN clients (their traffic may bypass or block the local network).</summary>
    [GeneratedRegex("(vpn|tailscale|zerotier|wireguard|nordlynx|wintun|openvpn|tap-windows|^utun|^tun|^ppp|ipsec|anyconnect|globalprotect|fortinet|forticlient|pulse secure|proton)", RegexOptions.IgnoreCase)]
    private static partial Regex VpnHints();

    /// <summary>True if a VPN adapter is up (best effort, by adapter name/description).</summary>
    public static bool DetectVpn()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(ni =>
                ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && (VpnHints().IsMatch(ni.Name) || VpnHints().IsMatch(ni.Description))
                && ni.GetIPProperties().UnicastAddresses.Count > 0);
        }
        catch { return false; }
    }

    readonly Timer _timer;
    readonly Timer _wifiTimer;
    readonly Lock _gate = new();
    string _lastKey = "";
    public NetworkState State { get; private set; } = NetworkState.Empty;

    /// <summary>(new state, primaryAddressChanged)</summary>
    public event Action<NetworkState, bool>? Changed;

    public NetworkMonitor(TimeSpan? interval = null)
    {
        var period = interval ?? TimeSpan.FromSeconds(3);
        _timer = new Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
        _wifiTimer = new Timer(_ => _ = PollWifiAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _period = period;
    }

    readonly TimeSpan _period;

    public void Start()
    {
        NetworkChange.NetworkAddressChanged += OnOsChange;
        NetworkChange.NetworkAvailabilityChanged += OnOsChange;
        Poll();
        _ = PollWifiAsync();
        _timer.Change(_period, _period);
        _wifiTimer.Change(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8));
    }

    void OnOsChange(object? s, EventArgs e) => Refresh();

    public void Refresh()
    {
        Poll();
        _ = PollWifiAsync();
    }

    public static InterfaceKind Classify(NetworkInterface ni)
    {
        if (VirtualHints().IsMatch(ni.Name) || VirtualHints().IsMatch(ni.Description)) return InterfaceKind.Virtual;
        return ni.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => InterfaceKind.Wifi,
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => InterfaceKind.Ethernet,
            _ => InterfaceKind.Other,
        };
    }

    public static List<LanInterface> GetLanInterfaces()
    {
        var list = new List<LanInterface>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var addr = ua.Address.ToString();
                // Private only; APIPA (169.254) means DHCP failed – unusable for phones.
                if (!LanAddress.IsLan(ua.Address) || addr.StartsWith("127.") || addr.StartsWith("169.254.")) continue;
                list.Add(new LanInterface(ni.Name, ni.Description, addr, ua.IPv4Mask.ToString(), Classify(ni)));
            }
        }
        return Sort(list);
    }

    public static List<LanInterface> Sort(IEnumerable<LanInterface> items) =>
        items.OrderBy(i => (int)i.Kind)
            .ThenBy(i => i.Address.StartsWith("192.168.") ? 0 : 1)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static bool IsInLocalSubnet(string ip, IReadOnlyList<LanInterface> interfaces) =>
        ip is "127.0.0.1" or "::1" || interfaces.Any(i => LanAddress.SameSubnet(ip, i.Address, i.Netmask));

    void Poll()
    {
        List<LanInterface> interfaces;
        try { interfaces = GetLanInterfaces(); } catch { return; }
        var vpn = DetectVpn();
        lock (_gate) Update(State with { Interfaces = interfaces, VpnActive = vpn });
    }

    async Task PollWifiAsync()
    {
        var (ssid, connected) = await ReadWifiAsync().ConfigureAwait(false);
        lock (_gate) Update(State with { Ssid = ssid, WifiConnected = connected });
    }

    void Update(NetworkState next)
    {
        var key = string.Join("|", next.Interfaces.Select(i => i.Cidr + i.Name)) + "#" + next.Ssid + "#" + next.WifiConnected + "#" + next.VpnActive;
        if (key == _lastKey) return;
        var prevPrimary = State.Primary?.Address;
        _lastKey = key;
        State = next;
        Changed?.Invoke(next, prevPrimary != next.Primary?.Address);
    }

    /// <summary>
    /// SSID of the connected Wi-Fi via `netsh`. On Windows 11 24H2+ Windows only reveals
    /// the SSID to desktop apps when Location access is allowed; we report null otherwise.
    /// </summary>
    public static async Task<(string? Ssid, bool? Connected)> ReadWifiAsync()
    {
        if (!OperatingSystem.IsWindows()) return (null, null);
        try
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => Regex.IsMatch(l, @"^SSID\s*:"));
            var ssid = line?[(line.IndexOf(':') + 1)..].Trim();
            if (string.IsNullOrEmpty(ssid)) return (null, output.Contains("SSID") ? false : null);
            return (ssid, true);
        }
        catch { return (null, null); }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnOsChange;
        NetworkChange.NetworkAvailabilityChanged -= OnOsChange;
        _timer.Dispose();
        _wifiTimer.Dispose();
    }
}
