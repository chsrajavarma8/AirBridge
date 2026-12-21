using AirBridge.Desktop.Services;
using AirBridge.Server;
using AirBridge.Server.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AirBridge.Desktop.ViewModels;

static class Fmt
{
    public static string Bytes(double n) => TransferManager.FormatBytes(n);

    public static string Eta(double? seconds, Localizer loc)
    {
        if (seconds is not { } s || double.IsInfinity(s) || s <= 0) return "";
        var t = TimeSpan.FromSeconds(Math.Ceiling(s));
        return t.TotalHours >= 1 ? loc.F("Eta.Hours", (int)t.TotalHours, t.Minutes) : t.TotalMinutes >= 1 ? loc.F("Eta.Minutes", (int)t.TotalMinutes, t.Seconds) : loc.F("Eta.Seconds", t.Seconds);
    }
}

/// <summary>A phone asking to pair: shows its name and the 6-digit code to compare.</summary>
public sealed partial class PairingItemViewModel(ShareService share) : ObservableObject
{
    long _expiresAt;

    public string Id { get; private set; } = "";
    [ObservableProperty] public partial string DeviceName { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial string Code { get; private set; } = "";
    [ObservableProperty] public partial bool DesktopConfirmed { get; private set; }
    [ObservableProperty] public partial string Hint { get; private set; } = "";
    [ObservableProperty] public partial string Countdown { get; private set; } = "";
    [ObservableProperty] public partial bool CanConfirm { get; private set; } = true;

    public void Update(PairingRequestInfo p, Localizer loc)
    {
        Id = p.Id;
        DeviceName = p.DeviceName;
        Detail = $"{p.Platform} · {p.Ip}";
        // The code exists only once both devices have exchanged keys (it is derived from them).
        Code = p.Code is { Length: 6 } c ? $"{c[..3]} {c[3..]}" : "··· ···";
        DesktopConfirmed = p.DesktopConfirmed;
        CanConfirm = !p.DesktopConfirmed && p.Code is not null;
        Hint = p.Code is null ? loc["Pair.Exchanging"]
            : p.DesktopConfirmed ? loc["Pair.WaitPhone"] : p.DeviceConfirmed ? loc["Pair.PhoneConfirmed"] : loc["Pair.Compare"];
        _expiresAt = p.ExpiresAt;
        Tick(loc);
    }

    public void Tick(Localizer loc)
    {
        var left = Math.Max(0, (_expiresAt - AirBridge.Server.Clock.Now()) / 1000);
        Countdown = loc.F("Pair.Expires", left / 60, (left % 60).ToString("00"));
    }

    [RelayCommand]
    void Confirm()
    {
        if (CanConfirm) share.Pairing.ConfirmDesktop(Id, Code.Replace(" ", ""));
    }

    [RelayCommand]
    void Reject() => share.Pairing.Reject(Id);

    [RelayCommand]
    void Regenerate() => share.Pairing.Regenerate(Id);
}

public sealed partial class DeviceItemViewModel : ObservableObject
{
    public string Id { get; private set; } = "";
    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial bool Connected { get; private set; }
    [ObservableProperty] public partial string StateText { get; private set; } = "";
    [ObservableProperty] public partial bool QuickSaveAllowed { get; private set; }
    [ObservableProperty] public partial string? Warning { get; private set; }
    [ObservableProperty] public partial string Dates { get; private set; } = "";

    public void Update(DeviceInfo d, Localizer loc)
    {
        Id = d.Id;
        Name = d.Name;
        Connected = d.Connected;
        QuickSaveAllowed = d.QuickSaveAllowed;
        StateText = d.Connected ? loc["Device.Connected"] : loc["Device.Offline"];
        static string When(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("g");
        Detail = $"{d.Platform} · {d.Ip}";
        Dates = $"{loc.F("Device.FirstPaired", When(d.PairedAt))} · {loc.F("Device.LastSeen", When(d.LastSeen))} · {loc.F("Device.Expires", When(d.ExpiresAt))}";
        Warning = d.Connected && !d.SameSubnet ? loc["Device.OtherSubnet"] : null;
    }

    public override string ToString() => Name;
}

/// <summary>One "iPhone wants to send N files" decision (a batch).</summary>
public sealed partial class IncomingOfferViewModel(ShareService share, string batchId) : ObservableObject
{
    List<string> _ids = [];
    public string BatchId { get; } = batchId;
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Files { get; private set; } = "";
    [ObservableProperty] public partial string SizeText { get; private set; } = "";

    public void Update(IReadOnlyList<TransferInfo> items, Localizer loc)
    {
        _ids = items.Select(i => i.Id).ToList();
        var sender = items[0].DeviceName;
        Title = items.Count == 1 ? loc.F("Offer.One", sender) : loc.F("Offer.Many", sender, items.Count);
        Files = string.Join("\n", items.Take(4).Select(i => i.Name)) + (items.Count > 4 ? "\n" + loc.F("Offer.More", items.Count - 4) : "");
        SizeText = Fmt.Bytes(items.Sum(i => i.Size));
    }

    [RelayCommand]
    void Accept()
    {
        foreach (var id in _ids) share.Transfers.AcceptIncoming(id);
    }

    [RelayCommand]
    void Reject()
    {
        foreach (var id in _ids) share.Transfers.RejectIncoming(id);
    }
}

/// <summary>A transfer in progress (or just finished – it disappears a few seconds later; nothing is kept).</summary>
public sealed partial class TransferItemViewModel(ShareService share, string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string Glyph { get; private set; } = "";
    [ObservableProperty] public partial double Percent { get; private set; }
    [ObservableProperty] public partial bool Indeterminate { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial bool CanCancel { get; private set; }
    [ObservableProperty] public partial bool Done { get; private set; }
    [ObservableProperty] public partial bool Failed { get; private set; }
    [ObservableProperty] public partial bool ShowProgress { get; private set; }
    [ObservableProperty] public partial string? LocalPath { get; private set; }
    [ObservableProperty] public partial bool CanOpen { get; private set; }
    [ObservableProperty] public partial bool Encrypted { get; private set; }
    [ObservableProperty] public partial string? Caution { get; private set; }

    public void Update(TransferInfo t, Localizer loc)
    {
        Name = t.Name;
        var toDesktop = t.Direction == TransferDirection.ToDesktop;
        Glyph = toDesktop ? "\uE896" : "\uE898"; // Download / Upload
        Percent = t.Size > 0 ? Math.Min(100, t.Bytes * 100.0 / t.Size) : t.Status == TransferStatus.Completed ? 100 : 0;
        Indeterminate = t.Status is TransferStatus.Preparing or TransferStatus.Verifying or TransferStatus.Connecting;
        CanCancel = !t.Status.IsFinished();
        Done = t.Status == TransferStatus.Completed;
        Failed = t.Status is TransferStatus.Failed or TransferStatus.Cancelled;
        ShowProgress = !t.Status.IsFinished();
        LocalPath = t.LocalPath;
        CanOpen = Done && toDesktop && t.LocalPath is not null;
        Encrypted = t.Encrypted;
        Caution = toDesktop && Shell.IsRiskyType(t.Name) ? loc["Transfer.Executable"] : null;
        var dir = toDesktop ? loc.F("Transfer.From", t.DeviceName) : loc.F("Transfer.To", t.DeviceName);
        StatusText = t.Status switch
        {
            TransferStatus.Waiting => toDesktop ? loc["Transfer.Waiting"] : loc["Transfer.WaitingPhone"],
            TransferStatus.Preparing => loc["Transfer.Preparing"],
            TransferStatus.Connecting => t.Message ?? loc["Transfer.Connecting"],
            TransferStatus.Transferring => $"{Fmt.Bytes(t.Bytes)} / {Fmt.Bytes(t.Size)} · {Fmt.Bytes(t.Speed)}/s {Fmt.Eta(t.EtaSeconds, loc)}".Trim(),
            TransferStatus.Verifying => loc["Transfer.Verifying"],
            TransferStatus.Completed => toDesktop ? loc["Transfer.Saved"] : loc["Transfer.Sent"],
            TransferStatus.Failed => t.Message ?? loc["Transfer.Failed"],
            TransferStatus.Cancelled => t.Message ?? loc["Transfer.Cancelled"],
            _ => "",
        };
        Detail = $"{dir} · {Fmt.Bytes(t.Size)}" + (t.Encrypted ? " · " + loc["Transfer.Encrypted"] : " · " + loc["Transfer.NotEncrypted"])
                 + (Done && t.VerifiedBy is not null ? " · " + loc["Transfer.Verified"] : "");
    }

    [RelayCommand]
    void Cancel() => share.Transfers.Cancel(Id, byDesktop: true);

    [RelayCommand]
    void Open()
    {
        if (LocalPath is not null && File.Exists(LocalPath)) Shell.Reveal(LocalPath);
    }
}

/// <summary>A paired phone asking to connect while "Confirm every connection" is on.</summary>
public sealed partial class ConnectionRequestViewModel(ShareService share, string sid) : ObservableObject
{
    public string Sid { get; } = sid;
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";

    public void Update(string deviceName, string ip, Localizer loc)
    {
        Title = loc.F("Connect.Title", deviceName);
        Detail = ip;
    }

    [RelayCommand]
    void Allow() => share.ApproveConnection(Sid);

    [RelayCommand]
    void Deny() => share.DenyConnection(Sid);
}

public static class Shell
{
    static readonly HashSet<string> Risky = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".reg", ".dll", ".cpl", ".jar", ".url", ".iso", ".img", ".vhd", ".vhdx", ".docm", ".xlsm", ".pptm",
    };

    /// <summary>Program, script, shortcut or disk-image types that can run code when opened.</summary>
    public static bool IsRiskyType(string name) => Risky.Contains(Path.GetExtension(name));

    /// <summary>Opens Explorer with the file selected (never executes the file).</summary>
    public static void Reveal(string path) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });

    public static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
    }

    public static void OpenUri(string uri) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
}
