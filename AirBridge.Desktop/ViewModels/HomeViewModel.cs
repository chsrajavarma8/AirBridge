using System.Collections.ObjectModel;
using AirBridge.Desktop.Services;
using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AirBridge.Desktop.ViewModels;

public enum ConnectionKind { Stopped, Starting, NoNetwork, Waiting, Connected, Error }

/// <summary>State of the Home screen and the window header. Refreshed (throttled) from <see cref="ShareService.Changed"/>.</summary>
public sealed partial class HomeViewModel : ObservableObject
{
    readonly ShareService _share;
    readonly SettingsService _settings;
    readonly DispatcherQueue _dispatcher;
    readonly DispatcherQueueTimer _throttle;
    readonly DispatcherQueueTimer _bannerTimer;
    string? _qrFor;

    public Localizer Loc { get; }

    public HomeViewModel(ShareService share, SettingsService settings, Localizer loc)
    {
        _share = share;
        _settings = settings;
        Loc = loc;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _throttle = _dispatcher.CreateTimer();
        _throttle.Interval = TimeSpan.FromMilliseconds(120);
        _throttle.IsRepeating = false;
        _throttle.Tick += (_, _) => Refresh();
        _bannerTimer = _dispatcher.CreateTimer();
        _bannerTimer.Interval = TimeSpan.FromSeconds(6);
        _bannerTimer.IsRepeating = false;
        _bannerTimer.Tick += (_, _) => SavedBanner = null;
        share.Changed += Schedule;
        settings.Changed += Schedule;
        loc.PropertyChanged += (_, _) => Refresh();
        // Pairing codes expire: tick once a second while something is pending so the countdown is live.
        var clock = _dispatcher.CreateTimer();
        clock.Interval = TimeSpan.FromSeconds(1);
        clock.Tick += (_, _) => { foreach (var p in Pending) p.Tick(Loc); };
        clock.Start();
        Refresh();
    }

    void Schedule()
    {
        if (!_dispatcher.HasThreadAccess) { _dispatcher.TryEnqueue(Schedule); return; }
        if (!_throttle.IsRunning) _throttle.Start();
    }

    // ------------------------------------------------------------------ server / network

    [ObservableProperty] public partial ConnectionKind Kind { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial bool ServerRunning { get; private set; }
    [ObservableProperty] public partial bool ServerStarting { get; private set; }
    [ObservableProperty] public partial string ServerStatusText { get; private set; } = "";
    [ObservableProperty] public partial string? ServerError { get; private set; }
    [ObservableProperty] public partial string? Url { get; private set; }
    [ObservableProperty] public partial BitmapImage? Qr { get; private set; }
    [ObservableProperty] public partial bool HasQr { get; private set; }
    [ObservableProperty] public partial string Ssid { get; private set; } = "";
    [ObservableProperty] public partial string Ipv4 { get; private set; } = "";
    [ObservableProperty] public partial string PortText { get; private set; } = "";
    [ObservableProperty] public partial string InterfaceText { get; private set; } = "";
    [ObservableProperty] public partial string NetworkStatusText { get; private set; } = "";
    [ObservableProperty] public partial string ConnectionStatusText { get; private set; } = "";
    [ObservableProperty] public partial string LaptopName { get; private set; } = "";
    [ObservableProperty] public partial string ServerName { get; private set; } = "";
    [ObservableProperty] public partial string? NetworkWarning { get; private set; }
    [ObservableProperty] public partial bool FirewallMissing { get; private set; }
    [ObservableProperty] public partial bool MultipleInterfaces { get; private set; }
    [ObservableProperty] public partial LanInterface? SelectedInterface { get; set; }

    public ObservableCollection<LanInterface> Interfaces { get; } = [];

    partial void OnSelectedInterfaceChanged(LanInterface? value)
    {
        if (value is not null && value.Name != _settings.Value.PreferredInterface && Interfaces.Contains(value))
            _settings.Update(s => s.PreferredInterface = value.Name);
    }

    // ------------------------------------------------------------------ pairing & devices

    public ObservableCollection<PairingItemViewModel> Pending { get; } = [];
    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    [ObservableProperty] public partial bool HasPending { get; private set; }
    [ObservableProperty] public partial bool WaitingForDevice { get; private set; }
    [ObservableProperty] public partial bool HasPaired { get; private set; }
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial bool PairingEnabled { get; private set; }
    [ObservableProperty] public partial string PairingSummary { get; private set; } = "";
    [ObservableProperty] public partial DeviceItemViewModel? Target { get; set; }

    // ------------------------------------------------------------------ transfers (transient only – no history)

    public ObservableCollection<IncomingOfferViewModel> Offers { get; } = [];
    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];
    [ObservableProperty] public partial bool HasOffers { get; private set; }
    [ObservableProperty] public partial bool HasTransfers { get; private set; }
    [ObservableProperty] public partial string? SavedBanner { get; set; }
    [ObservableProperty] public partial string? SendError { get; set; }
    [ObservableProperty] public partial bool QuickSaveOn { get; private set; }
    [ObservableProperty] public partial string QuickSaveText { get; private set; } = "";
    [ObservableProperty] public partial bool MultipleDevices { get; private set; }

    // ------------------------------------------------------------------ security

    /// <summary>"Encrypt transfers" (same setting as Settings → Security). Turning it off goes through a warning (see HomePage).</summary>
    [ObservableProperty] public partial bool EncryptionOn { get; private set; }
    [ObservableProperty] public partial string EncryptionText { get; private set; } = "";
    public ObservableCollection<ConnectionRequestViewModel> ConnectionRequests { get; } = [];
    [ObservableProperty] public partial bool HasConnectionRequests { get; private set; }

    public void SetEncryption(bool on)
    {
        if (on != _settings.Value.RequireEncryption) _settings.Update(s => s.RequireEncryption = on);
        Refresh();
    }

    public void ShowSaved(string text)
    {
        SavedBanner = text;
        _bannerTimer.Stop();
        _bannerTimer.Start();
    }

    // ------------------------------------------------------------------ refresh

    public void Refresh()
    {
        // Server events arrive on Kestrel threads; bound collections may only change on the UI thread.
        if (!_dispatcher.HasThreadAccess) { _dispatcher.TryEnqueue(Refresh); return; }
        var net = _share.Network.State;
        var status = _share.Server.Status;
        var iface = _share.SelectedInterface;
        var devices = _share.Devices;
        var connected = devices.Where(d => d.Connected).ToList();

        ServerRunning = status.Running;
        ServerStarting = status.Starting;
        ServerError = status.Error;
        Url = _share.Url;
        LaptopName = _settings.DeviceName;
        ServerName = _settings.ServerName;
        Ssid = net.Ssid ?? (iface?.Kind == InterfaceKind.Wifi ? Loc["Common.Unknown"] : Loc["Network.NotWifi"]);
        Ipv4 = iface?.Address ?? "—";
        PortText = status.Port?.ToString() ?? (_settings.Value.Port + " " + Loc["Network.NotListening"]);
        InterfaceText = iface is null ? "—" : iface.Name.Equals(Loc["Kind." + iface.Kind], StringComparison.OrdinalIgnoreCase) ? iface.Name : $"{iface.Name} ({Loc["Kind." + iface.Kind]})";
        ServerStatusText = status.Running ? Loc["Server.Running"] : status.Starting ? Loc["Server.Starting"] : status.Error is not null ? Loc["Server.Failed"] : Loc["Server.Stopped"];
        NetworkStatusText = iface is null ? Loc["Network.None"] : net.WifiConnected == false && iface.Kind == InterfaceKind.Wifi ? Loc["Network.WifiDown"] : Loc["Network.Connected"];
        QuickSaveOn = _settings.QuickSave;
        QuickSaveText = QuickSaveOn ? Loc["QuickSave.On"] : Loc["QuickSave.Off"];
        PairingEnabled = _share.PairingEnabled;
        EncryptionOn = _settings.RequireEncryption;
        EncryptionText = EncryptionOn ? Loc["Encrypt.HeaderOn"] : Loc["Encrypt.HeaderOff"];

        Kind = status.Starting ? ConnectionKind.Starting
            : !status.Running ? (status.Error is not null ? ConnectionKind.Error : ConnectionKind.Stopped)
            : iface is null ? ConnectionKind.NoNetwork
            : connected.Count > 0 ? ConnectionKind.Connected
            : ConnectionKind.Waiting;
        StatusText = Kind switch
        {
            ConnectionKind.Connected => connected.Count == 1 ? Loc.F("Status.ConnectedTo", connected[0].Name) : Loc.F("Status.ConnectedMany", connected.Count),
            ConnectionKind.Waiting => Loc["Status.Waiting"],
            ConnectionKind.NoNetwork => Loc["Status.NoNetwork"],
            ConnectionKind.Starting => Loc["Server.Starting"],
            ConnectionKind.Error => Loc["Server.Failed"],
            _ => Loc["Server.Stopped"],
        };
        ConnectionStatusText = connected.Count > 0 ? StatusText : devices.Count > 0 ? Loc["Status.PairedOffline"] : Loc["Status.NoDevice"];

        // Interfaces (for the QR address picker)
        Sync(Interfaces, net.Interfaces, (a, b) => a == b, (_, b) => b);
        MultipleInterfaces = Interfaces.Count > 1;
        if (!Equals(SelectedInterface, iface)) SelectedInterface = iface;

        // Diagnostics → a single actionable warning
        var diag = _share.Diagnostics;
        FirewallMissing = status.Running && diag.Firewall == FirewallState.Missing;
        NetworkWarning = !status.Running ? null
            : iface is null ? Loc["Warn.NoNetwork"]
            : iface.Kind == InterfaceKind.Virtual ? Loc["Warn.Virtual"]
            : diag.NetworkCategory == "Public" ? Loc["Warn.PublicNetwork"]
            : FirewallMissing ? Loc["Warn.Firewall"]
            : diag.SelfReachable == false ? Loc["Warn.NotReachable"]
            : net.VpnActive ? Loc["Warn.Vpn"]
            : null;

        // QR
        if (Url != _qrFor)
        {
            _qrFor = Url;
            _ = UpdateQrAsync(Url);
        }

        // Pairing
        var pending = _share.Pairing.List().Where(p => p.Status == AirBridge.Server.PairingStatus.Pending).ToList();
        Sync(Pending, pending, (vm, p) => vm.Id == p.Id, (vm, p) =>
        {
            vm ??= new PairingItemViewModel(_share);
            vm.Update(p, Loc);
            return vm;
        });
        HasPending = Pending.Count > 0;

        var waiting = _share.Server.Channels.AwaitingApproval();
        Sync(ConnectionRequests, waiting, (vm, c) => vm.Sid == c.Sid, (vm, c) =>
        {
            vm ??= new ConnectionRequestViewModel(_share, c.Sid);
            vm.Update(_share.Sessions.Get(c.DeviceId)?.Name ?? "?", c.Ip, Loc);
            return vm;
        });
        HasConnectionRequests = ConnectionRequests.Count > 0;

        Sync(Devices, devices, (vm, d) => vm.Id == d.Id, (vm, d) =>
        {
            vm ??= new DeviceItemViewModel();
            vm.Update(d, Loc);
            return vm;
        });
        HasPaired = Devices.Count > 0;
        MultipleDevices = Devices.Count > 1;
        IsConnected = connected.Count > 0;
        WaitingForDevice = !HasPending && !IsConnected && status.Running;
        PairingSummary = !status.Running ? Loc["Pair.ServerOff"]
            : !PairingEnabled ? Loc["Pair.Disabled"]
            : HasPaired && !IsConnected ? Loc["Pair.Reconnect"]
            : Loc["Pair.Waiting"];
        if (Target is null || !Devices.Contains(Target) || !Target.Connected)
            Target = Devices.FirstOrDefault(d => d.Connected) ?? Devices.FirstOrDefault();

        // Transfers: incoming offers awaiting a decision, and live progress.
        var all = _share.Transfers.List();
        var offers = all.Where(t => t.Direction == TransferDirection.ToDesktop && t.Status == TransferStatus.Waiting)
            .GroupBy(t => t.BatchId).ToList();
        Sync(Offers, offers, (vm, g) => vm.BatchId == g.Key, (vm, g) =>
        {
            vm ??= new IncomingOfferViewModel(_share, g.Key);
            vm.Update(g.ToList(), Loc);
            return vm;
        });
        HasOffers = Offers.Count > 0;

        var live = all.Where(t => !(t.Direction == TransferDirection.ToDesktop && t.Status == TransferStatus.Waiting)).ToList();
        Sync(Transfers, live, (vm, t) => vm.Id == t.Id, (vm, t) =>
        {
            vm ??= new TransferItemViewModel(_share, t.Id);
            vm.Update(t, Loc);
            return vm;
        });
        HasTransfers = Transfers.Count > 0;
    }

    async Task UpdateQrAsync(string? url)
    {
        if (url is null)
        {
            Qr = null;
            HasQr = false;
            return;
        }
        var img = await QrCodeService.RenderAsync(url);
        if (url == _qrFor)
        {
            Qr = img;
            HasQr = true;
        }
    }

    /// <summary>Updates a bound collection in place (keeps item identity, so rows don't flicker or lose focus).</summary>
    static void Sync<TVm, TSrc>(ObservableCollection<TVm> target, IReadOnlyList<TSrc> source, Func<TVm, TSrc, bool> same, Func<TVm?, TSrc, TVm> make)
    {
        for (var i = target.Count - 1; i >= 0; i--)
            if (!source.Any(s => same(target[i], s))) target.RemoveAt(i);
        for (var i = 0; i < source.Count; i++)
        {
            var existing = target.FirstOrDefault(t => same(t, source[i]));
            var vm = make(existing, source[i]);
            if (existing is null) target.Insert(Math.Min(i, target.Count), vm);
            else
            {
                var at = target.IndexOf(existing);
                if (at != i && i < target.Count) target.Move(at, i);
                if (!ReferenceEquals(existing, vm)) target[target.IndexOf(existing)] = vm;
            }
        }
    }

    // ------------------------------------------------------------------ commands

    [RelayCommand]
    async Task StartServer() => await _share.StartServerAsync();

    [RelayCommand]
    void EnablePairing() => _share.PairingEnabled = true;

    /// <summary>Panic button: stops the server, ends all connections and cancels all transfers.</summary>
    [RelayCommand]
    async Task StopSharing() => await _share.StopSharingAsync();

    [RelayCommand]
    void CopyUrl()
    {
        if (Url is null) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(Url);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    [RelayCommand]
    async Task AllowFirewall() => await _share.AllowThroughFirewallAsync();

    [RelayCommand]
    void RefreshNetwork() => _share.RefreshNetwork();

    public bool SendFiles(IReadOnlyList<string> paths)
    {
        SendError = null;
        if (Target is null) return false;
        try
        {
            var created = _share.SendFiles(Target.Id, paths);
            if (created.Count == 0) SendError = Loc["Send.NothingToSend"];
            return created.Count > 0;
        }
        catch (FileTooLargeForEncryptionException e)
        {
            SendError = Loc.F("Send.TooLargeEncrypted", e.FileName, e.Limit / (1024 * 1024));
            return false;
        }
        catch (Exception e)
        {
            SendError = e.Message;
            return false;
        }
    }
}
