using System.Diagnostics;
using AirBridge.Host;
using AirBridge.Server;
using AirBridge.Server.Security;
using AirBridge.Server.Transfers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using QRCoder;

namespace AirBridge.Gui;

/// <summary>
/// The AirBridge window for macOS and Linux: Connect (QR code, pairing codes and requests), Send,
/// Devices, Settings and About. Everything shown here comes from the running engine.
/// </summary>
public sealed class MainWindow : Window
{
    readonly Engine _e;
    readonly PinProtector _pin = new();
    DateTime _unlockedUntil = DateTime.MinValue;
    bool _dirty = true, _updating;

    // Header
    readonly TextBlock _status = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _encPill = Pill("", "#2E7D32");
    readonly Button _shareButton = new() { MinWidth = 130, HorizontalContentAlignment = HorizontalAlignment.Center };

    // Connect
    readonly Image _qr = new() { Width = 240, Height = 240 };
    readonly TextBlock _url = new() { FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _fingerprint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
    readonly StackPanel _warnings = new() { Spacing = 10 };
    readonly StackPanel _requests = new() { Spacing = 10 };
    string? _qrFor;
    string _requestsKey = "";

    // Send
    readonly ComboBox _device = new() { MinWidth = 260, PlaceholderText = "No phone connected" };
    readonly ToggleSwitch _encrypt = new() { OnContent = "Encrypt: on", OffContent = "Encrypt: off" };
    readonly StackPanel _transfers = new() { Spacing = 8 };
    readonly Dictionary<string, (ProgressBar Bar, TextBlock Info)> _transferRows = [];
    readonly TextBlock _sendMessage = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.OrangeRed };
    string _transfersKey = "", _devicesComboKey = "";

    // Devices
    readonly StackPanel _devices = new() { Spacing = 8 };
    string _devicesKey = "";

    // Settings
    readonly ContentControl _settingsHost = new();

    public MainWindow(Engine engine)
    {
        _e = engine;
        Title = "AirBridge";
        Width = 1000;
        Height = 720;
        MinWidth = 760;
        MinHeight = 560;
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("icon.png"))
            if (icon is not null) Icon = new WindowIcon(icon);

        Avalonia.Automation.AutomationProperties.SetName(_encrypt, "Encrypt");
        _shareButton.Click += async (_, _) => await ToggleSharing();
        _encrypt.IsCheckedChanged += async (_, _) => await EncryptChanged(_encrypt);

        var tabs = new TabControl
        {
            Margin = new Thickness(12, 0, 12, 12),
            ItemsSource = new[]
            {
                new TabItem { Header = "Connect", Content = Scroll(BuildConnect()) },
                new TabItem { Header = "Send", Content = Scroll(BuildSend()) },
                new TabItem { Header = "Devices", Content = Scroll(BuildDevices()) },
                new TabItem { Header = "Settings", Content = Scroll(_settingsHost) },
                new TabItem { Header = "About", Content = Scroll(BuildAbout()) },
            },
        };
        tabs.SelectionChanged += async (_, _) =>
        {
            if (tabs.SelectedIndex == 3) await ShowSettings();
            else if (tabs.SelectedIndex == 2 && !await Unlock("Enter your PIN to manage devices.")) tabs.SelectedIndex = 0;
        };

        var header = new DockPanel { Margin = new Thickness(20, 14, 20, 10) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _encPill, _shareButton } };
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        header.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { new TextBlock { Text = "AirBridge", FontSize = 22, FontWeight = FontWeight.Bold }, _status },
        });

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(tabs);
        Content = root;

        _e.Transfers.ConflictResolver = req => Dispatcher.UIThread.InvokeAsync(() => AskConflict(req));
        _e.Changed += () => _dirty = true;
        DispatcherTimer.Run(() => { if (_dirty) { _dirty = false; Refresh(); } return true; }, TimeSpan.FromMilliseconds(250));
        Opened += async (_, _) => { await _e.StartAsync(); _dirty = true; };
    }

    bool _closed;

    /// <summary>
    /// Closing the window stops sharing (ending connections, wiping keys, cancelling transfers) and quits.
    /// The first close is held until that has finished, without blocking the window.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closed || e.Cancel) return;
        e.Cancel = true;
        _ = ShutDownAsync();
    }

    async Task ShutDownAsync()
    {
        _status.Text = "Stopping…";
        try { await _e.DisposeAsync(); }
        finally
        {
            _closed = true;
            Close();
        }
    }

    // ------------------------------------------------------------------ building blocks

    static ScrollViewer Scroll(Control c) => new() { Content = new Border { Padding = new Thickness(8, 16), Child = c } };

    static TextBlock T(string text, double size = 14, FontWeight weight = FontWeight.Normal, double opacity = 1) =>
        new() { Text = text, FontSize = size, FontWeight = weight, Opacity = opacity, TextWrapping = TextWrapping.Wrap };

    static Border Card(params Control[] children) => new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0x16, 0x80, 0x80, 0x80)),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(18),
        Child = new StackPanel { Spacing = 10, Children = { } }.With(children),
    };

    static Border Pill(string text, string color) => new()
    {
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(10, 4),
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.Parse(color)),
        Child = new TextBlock { Text = text, Foreground = Brushes.White, FontWeight = FontWeight.SemiBold },
    };

    static void SetPill(Border pill, string text, string color)
    {
        pill.Background = new SolidColorBrush(Color.Parse(color));
        ((TextBlock)pill.Child!).Text = text;
    }

    static Button Btn(string text, Func<Task> onClick, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Classes.Add("accent");
        b.Click += async (_, _) => await onClick();
        return b;
    }

    static Button Btn(string text, Action onClick, bool accent = false) => Btn(text, () => { onClick(); return Task.CompletedTask; }, accent);

    static StackPanel Row(params Control[] c) => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }.With(c);

    async Task Copy(string text)
    {
        if (Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    // ------------------------------------------------------------------ Connect

    Control BuildConnect()
    {
        var qrCard = Card(
            T("Scan with your iPhone camera", 16, FontWeight.SemiBold),
            new Border { Background = Brushes.White, CornerRadius = new CornerRadius(8), Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Left, Child = _qr },
            T("or open this address in Safari:", 13, opacity: 0.8),
            _url,
            Row(Btn("Copy address", async () => { if (_e.Url is { } u) await Copy(u); })),
            _fingerprint,
            T("Your phone and this computer must be on the same Wi-Fi. Files go directly between them and never through the internet.", 12, opacity: 0.7));
        qrCard.Width = 320;
        qrCard.VerticalAlignment = VerticalAlignment.Top;

        var right = new StackPanel { Spacing = 12, Children = { _warnings, T("Requests", 16, FontWeight.SemiBold), _requests } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,20,*") };
        grid.Children.Add(qrCard);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        return grid;
    }

    void RefreshConnect()
    {
        var url = _e.Server.Running ? _e.Url : null;
        if (url != _qrFor)
        {
            _qrFor = url;
            if (url is null) _qr.Source = null;
            else
            {
                using var gen = new QRCodeGenerator();
                using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
                using var ms = new MemoryStream(new PngByteQRCode(data).GetGraphic(10));
                _qr.Source = new Bitmap(ms);
            }
        }
        _url.Text = url ?? (_e.Server.Running ? "No Wi-Fi address found" : "Sharing is stopped");
        _fingerprint.Text = _e.Fingerprint is { } fp
            ? $"HTTPS is on. Safari will warn about the certificate the first time. Continue only if this fingerprint matches what Safari shows:\nSHA-256 {fp}"
            : "";

        _warnings.Children.Clear();
        void Warn(string text, params string[] commands)
        {
            var card = Card(T(text));
            card.Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xA0, 0x00));
            var stack = (StackPanel)card.Child!;
            foreach (var c in commands)
                stack.Children.Add(Row(new SelectableTextBlock { Text = c, FontFamily = new FontFamily("monospace"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
                    Btn("Copy", async () => await Copy(c))));
            _warnings.Children.Add(card);
        }
        var net = _e.Network.State;
        if (_e.StartError is { } err) Warn(err);
        if (_e.Server.Running && net.Primary is null)
            Warn("This computer isn't connected to a Wi-Fi or local network with a private address. Connect to the same Wi-Fi as your phone.");
        if (net.VpnActive)
            Warn("A VPN seems to be on. Many VPNs block devices on the same Wi-Fi from reaching each other. If your phone can't connect, pause the VPN or allow local network access in its settings.");
        if (_e.Server.Running && _e.FirewallHelp() is { } fw) Warn(fw.Text, fw.Commands);

        var pairing = _e.Pairing.List().Where(p => p.Status == PairingStatus.Pending).ToList();
        var approvals = _e.Server.Channels.AwaitingApproval();
        var offers = _e.Transfers.List().Where(t => t.Direction == TransferDirection.ToDesktop && t.Status == TransferStatus.Waiting)
            .GroupBy(t => t.BatchId).ToList();
        var key = string.Join("|", pairing.Select(p => $"{p.Id}{p.Code}{p.DesktopConfirmed}")) + "#" +
                  string.Join("|", approvals.Select(a => a.Sid)) + "#" + string.Join("|", offers.Select(o => o.Key + o.Count()));
        if (key == _requestsKey) return;
        _requestsKey = key;
        _requests.Children.Clear();

        foreach (var p in pairing)
        {
            if (p.Code is null) { _requests.Children.Add(Card(T($"{p.DeviceName} is starting to pair…"))); continue; }
            var code = new TextBlock { Text = $"{p.Code[..3]} {p.Code[3..]}", FontSize = 40, FontWeight = FontWeight.Bold, LetterSpacing = 4 };
            var id = p.Id;
            _requests.Children.Add(Card(
                T($"{p.DeviceName} ({p.Platform}, {p.Ip}) wants to pair", 15, FontWeight.SemiBold),
                code,
                T(p.DesktopConfirmed
                    ? "Confirmed here. Now tap Confirm on the phone."
                    : "Check that the phone shows exactly the same code. If it does, confirm here and on the phone. If it doesn't, reject: someone may be interfering.", 13, opacity: 0.85),
                p.DesktopConfirmed ? new Control() : Row(Btn("Codes match – confirm", () => _e.ConfirmPairing(id), true), Btn("Reject", () => { _e.Pairing.Reject(id); }))));
        }
        foreach (var a in approvals)
        {
            var sid = a.Sid;
            _requests.Children.Add(Card(
                T($"{_e.Sessions.Get(a.DeviceId)?.Name ?? "A paired device"} ({a.Ip}) wants to connect", 15, FontWeight.SemiBold),
                T("You asked to approve every connection.", 13, opacity: 0.8),
                Row(Btn("Allow", () => _e.ApproveConnection(sid), true), Btn("Deny", () => _e.Server.Channels.Deny(sid)))));
        }
        foreach (var o in offers)
        {
            var items = o.ToList();
            var batch = o.Key;
            var size = TransferManager.FormatBytes(items.Sum(i => i.Size));
            var enc = items.All(i => i.Encrypted);
            var list = string.Join("\n", items.Take(6).Select(i => "•  " + i.Name)) + (items.Count > 6 ? $"\n…and {items.Count - 6} more" : "");
            _requests.Children.Add(Card(
                Row(T($"{items[0].DeviceName} wants to send {items.Count} file{(items.Count == 1 ? "" : "s")} ({size})", 15, FontWeight.SemiBold),
                    enc ? Pill("🔒 Encrypted", "#2E7D32") : Pill("Not encrypted", "#C62828")),
                T(list, 13),
                T($"They will be saved in {_e.Config.DownloadDir}", 12, opacity: 0.7),
                Row(Btn("Accept", () => Decide(batch, true), true), Btn("Decline", () => Decide(batch, false)))));
        }
        if (_requests.Children.Count == 0)
            _requests.Children.Add(T("Nothing waiting. Pairing requests and files your phone wants to send appear here.", 13, opacity: 0.7));
    }

    void Decide(string batch, bool accept)
    {
        foreach (var t in _e.Transfers.List().Where(t => t.BatchId == batch && t.Status == TransferStatus.Waiting))
            if (accept) _e.Transfers.AcceptIncoming(t.Id); else _e.Transfers.RejectIncoming(t.Id);
    }

    // ------------------------------------------------------------------ Send

    Control BuildSend()
    {
        var drop = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    T("Drop files or folders here", 16, FontWeight.SemiBold),
                    Row(Btn("Choose files…", PickFiles, true), Btn("Choose a folder…", PickFolder)),
                },
            },
        };
        DragDrop.SetAllowDrop(drop, true);
        drop.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            SendPaths(paths);
        });
        return new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Card(
                    Row(T("Send to", 14, FontWeight.SemiBold).Centered(), _device),
                    Row(_encrypt, T("Encrypted files are locked on this computer and unlocked only on your phone.", 12, opacity: 0.75).Centered())),
                drop,
                _sendMessage,
                _transfers,
            },
        };
    }

    async Task PickFiles()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = "Choose files to send" });
        SendPaths(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    async Task PickFolder()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to send" });
        SendPaths(folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    void SendPaths(List<string> paths)
    {
        if (paths.Count == 0) return;
        if (_device.SelectedItem is not ComboBoxItem { Tag: string id })
        {
            _sendMessage.Text = "Connect your phone first: scan the QR code on the Connect tab.";
            return;
        }
        _sendMessage.Text = _e.Send(id, paths) ?? "";
        _dirty = true;
    }

    void RefreshSend()
    {
        var connected = _e.Server.Devices().Where(d => d.Connected).ToList();
        var comboKey = string.Join("|", connected.Select(d => d.Id + d.Name));
        if (comboKey != _devicesComboKey)
        {
            _devicesComboKey = comboKey;
            var selected = (_device.SelectedItem as ComboBoxItem)?.Tag as string;
            _device.ItemsSource = connected.Select(d => new ComboBoxItem { Content = $"{d.Name} ({d.Platform})", Tag = d.Id }).ToList();
            var items = (List<ComboBoxItem>)_device.ItemsSource;
            _device.SelectedItem = items.FirstOrDefault(i => (string)i.Tag! == selected) ?? items.FirstOrDefault();
        }

        var list = _e.Transfers.List().Where(t => !(t.Direction == TransferDirection.ToDesktop && t.Status == TransferStatus.Waiting)).ToList();
        var key = string.Join("|", list.Select(t => t.Id + t.Status));
        if (key != _transfersKey)
        {
            _transfersKey = key;
            _transfers.Children.Clear();
            _transferRows.Clear();
            foreach (var t in list)
            {
                var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6 };
                var info = T("", 12, opacity: 0.8);
                var id = t.Id;
                var head = Row(T((t.Direction == TransferDirection.ToDesktop ? "From " : "To ") + t.DeviceName + ":  " + t.Name, 14, FontWeight.SemiBold).Centered(),
                    t.Encrypted ? Pill("🔒 Encrypted", "#2E7D32") : Pill("Not encrypted", "#C62828"));
                if (!t.Status.IsFinished()) head.Children.Add(Btn("Cancel", () => { _e.Transfers.Cancel(id, byDesktop: true); }));
                _transfers.Children.Add(Card(head, bar, info));
                _transferRows[t.Id] = (bar, info);
            }
        }
        foreach (var t in list)
        {
            if (!_transferRows.TryGetValue(t.Id, out var row)) continue;
            row.Bar.Value = t.Size > 0 ? (double)t.Bytes / t.Size : t.Status == TransferStatus.Completed ? 1 : 0;
            row.Info.Text = t.Status switch
            {
                TransferStatus.Completed => "Done – SHA-256 verified" + (t.LocalPath is { } p && t.Direction == TransferDirection.ToDesktop ? $" – saved as {Path.GetFileName(p)}" : ""),
                TransferStatus.Failed => "Failed: " + t.Message,
                TransferStatus.Cancelled => "Cancelled",
                TransferStatus.Waiting => "Waiting for the phone to accept…",
                TransferStatus.Verifying => "Checking the file…",
                _ => $"{TransferManager.FormatBytes(t.Bytes)} of {TransferManager.FormatBytes(t.Size)}" +
                     (t.Speed > 0 ? $" – {TransferManager.FormatBytes(t.Speed)}/s" : "") +
                     (t.EtaSeconds is { } eta ? $" – about {TimeSpan.FromSeconds(Math.Ceiling(eta)):m\\:ss} left" : ""),
            };
        }
    }

    // ------------------------------------------------------------------ Devices

    Control BuildDevices() => new StackPanel
    {
        Spacing = 14,
        Children =
        {
            T("Paired devices", 16, FontWeight.SemiBold),
            T("Devices you paired can connect without a new code until their pairing expires. Forgetting a device ends its connection and transfers; it must pair again.", 13, opacity: 0.8),
            _devices,
            Row(Btn("Disconnect all", async () =>
            {
                if (await Dialogs.Confirm(this, "Disconnect all devices?", "Every device is forgotten, its connection ends and its transfers stop. Each must pair again.", "Disconnect all"))
                    _e.Sessions.RevokeAll();
            })),
        },
    };

    void RefreshDevices()
    {
        var devices = _e.Server.Devices();
        var key = string.Join("|", devices.Select(d => $"{d.Id}{d.Connected}{d.LastSeen / 60000}"));
        if (key == _devicesKey) return;
        _devicesKey = key;
        _devices.Children.Clear();
        static string When(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("g");
        foreach (var d in devices)
        {
            var id = d.Id;
            _devices.Children.Add(Card(
                Row(T($"{d.Name} ({d.Platform})", 15, FontWeight.SemiBold).Centered(), d.Connected ? Pill("Connected", "#2E7D32") : Pill("Offline", "#757575")),
                T($"Paired {When(d.PairedAt)}  ·  Last seen {When(d.LastSeen)}  ·  Must pair again after {When(d.ExpiresAt)}", 12, opacity: 0.8),
                Row(Btn("Forget device", async () =>
                {
                    if (await Dialogs.Confirm(this, $"Forget {d.Name}?", "Its connection ends, its transfers stop and it must pair again.", "Forget"))
                        _e.Sessions.Revoke(id);
                }))));
        }
        if (devices.Count == 0) _devices.Children.Add(T("No paired devices.", 13, opacity: 0.7));
    }

    // ------------------------------------------------------------------ Header and sharing

    void Refresh()
    {
        var running = _e.Server.Running;
        _status.Text = running ? "● Sharing" : "○ Stopped";
        _status.Foreground = running ? new SolidColorBrush(Color.Parse("#2E7D32")) : Brushes.Gray;
        _shareButton.Content = running ? "Stop Sharing" : "Start Sharing";
        _shareButton.Classes.Set("accent", !running);
        SetPill(_encPill, _e.Config.RequireEncryption ? "🔒 Encrypted" : "Encryption off", _e.Config.RequireEncryption ? "#2E7D32" : "#C62828");
        _updating = true;
        _encrypt.IsChecked = _e.Config.RequireEncryption;
        _updating = false;
        RefreshConnect();
        RefreshSend();
        RefreshDevices();
    }

    async Task ToggleSharing()
    {
        if (_e.Server.Running)
        {
            if (!await Unlock("Enter your PIN to stop sharing.")) return;
            await _e.StopSharingAsync();
        }
        else await _e.StartAsync();
        _dirty = true;
    }

    async Task EncryptChanged(ToggleSwitch sender)
    {
        if (_updating) return;
        var on = sender.IsChecked == true;
        if (on == _e.Config.RequireEncryption) return;
        if (!on)
        {
            var ok = await Unlock("Enter your PIN to turn encryption off.") &&
                     await Dialogs.Confirm(this, "Turn off encryption?",
                         "Without encryption, anyone on this Wi-Fi who can watch the traffic could see and copy your files. " +
                         "Only turn it off on a network you fully trust.", "Turn off", "Keep encryption on");
            if (!ok)
            {
                _updating = true;
                sender.IsChecked = true;
                _updating = false;
                return;
            }
        }
        _e.Save(s => s.RequireEncryption = on);
        if (_settingsVisible) await ShowSettings();
    }

    async Task<ConflictChoice> AskConflict(ConflictRequest req)
    {
        var choice = await Dialogs.Choose(this, "A file with this name already exists",
            $"{req.Transfer.Name} is already in the folder. What should AirBridge do?", "Keep both", "Replace", "Skip");
        return choice switch { 1 => ConflictChoice.Replace, 2 => ConflictChoice.Skip, _ => ConflictChoice.KeepBoth };
    }

    // ------------------------------------------------------------------ PIN

    bool PinEnabled => !string.IsNullOrEmpty(_e.Config.Value.PinHash);

    async Task<bool> Unlock(string why)
    {
        if (!PinEnabled || DateTime.UtcNow < _unlockedUntil) return true;
        while (true)
        {
            if (_pin.LockoutRemaining > TimeSpan.Zero)
            {
                await Dialogs.Info(this, "Too many wrong PINs", $"Try again in {Math.Ceiling(_pin.LockoutRemaining.TotalSeconds)} seconds.");
                return false;
            }
            var pin = await Dialogs.AskPin(this, "PIN required", why);
            if (pin is null) return false;
            if (_pin.Check(pin, _e.Config.Value.PinHash!))
            {
                _unlockedUntil = DateTime.UtcNow.AddMinutes(5);
                return true;
            }
            why = "That PIN isn't right. Try again.";
        }
    }

    // ------------------------------------------------------------------ Settings

    bool _settingsVisible;

    async Task ShowSettings()
    {
        if (!await Unlock("Enter your PIN to open Settings."))
        {
            _settingsHost.Content = Card(T("Settings are locked with a PIN."), Btn("Unlock", ShowSettings, true));
            return;
        }
        _settingsVisible = true;
        _settingsHost.Content = BuildSettings();
    }

    Control BuildSettings()
    {
        var c = _e.Config;
        var v = c.Value;

        ToggleSwitch Switch(bool value, Action<bool> set)
        {
            var s = new ToggleSwitch { IsChecked = value, OnContent = "On", OffContent = "Off" };
            s.IsCheckedChanged += (_, _) => set(s.IsChecked == true);
            return s;
        }
        Control Setting(string title, string help, Control control)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,Auto") };
            g.Children.Add(new StackPanel { Spacing = 2, Children = { T(title, 14, FontWeight.SemiBold), T(help, 12, opacity: 0.75) } });
            Grid.SetColumn(control, 2);
            control.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(control);
            if (control is ToggleSwitch or NumericUpDown or ComboBox or TextBox) Avalonia.Automation.AutomationProperties.SetName(control, title);
            return g;
        }
        NumericUpDown Number(int value, int min, int max, Action<int> set)
        {
            var n = new NumericUpDown { Value = value, Minimum = min, Maximum = max, Increment = 1, FormatString = "0", Width = 150 };
            n.ValueChanged += (_, _) => { if (n.Value is { } x) set((int)x); };
            return n;
        }

        var folder = T(c.DownloadDir, 12, opacity: 0.75);
        var encrypt = new ToggleSwitch { IsChecked = v.RequireEncryption, OnContent = "On", OffContent = "Off" };
        Avalonia.Automation.AutomationProperties.SetName(encrypt, "Encrypt");
        encrypt.IsCheckedChanged += async (_, _) => await EncryptChanged(encrypt);
        var duplicates = new ComboBox { ItemsSource = new[] { "Keep both (add a number)", "Ask me" }, SelectedIndex = v.Duplicates == DuplicateMode.Ask ? 1 : 0, Width = 220 };
        duplicates.SelectionChanged += (_, _) => _e.Save(s => s.Duplicates = duplicates.SelectedIndex == 1 ? DuplicateMode.Ask : DuplicateMode.Rename);
        var https = Switch(v.UseHttps, async on => { _e.Save(s => s.UseHttps = on); await _e.RestartAsync(); _dirty = true; await ShowSettings(); });
        var port = Number(v.Port, 1024, 65535, _ => { });
        var logs = T($"Logs use {TransferManager.FormatBytes(_e.LogsSize())}. They never contain file contents, keys, PINs or full folder paths.", 12, opacity: 0.75);

        return new StackPanel
        {
            Spacing = 14,
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                T("Received files", 16, FontWeight.SemiBold),
                Card(
                    Setting("Save files to", c.DownloadDir, Row(
                        Btn("Change…", async () =>
                        {
                            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where should received files go?" });
                            if (picked.FirstOrDefault()?.TryGetLocalPath() is { } dir) { _e.Save(s => s.DownloadDir = dir); await ShowSettings(); }
                        }),
                        Btn("Open", () => OpenFolder(c.DownloadDir)))),
                    Setting("Quick Save", "Save files from your devices without asking first. Off: you accept each batch.", Switch(v.QuickSave, on => _e.Save(s => s.QuickSave = on))),
                    Setting("When a file already exists", "AirBridge never overwrites a file without asking.", duplicates)),

                T("Security", 16, FontWeight.SemiBold),
                Card(
                    Setting("Encrypt", "End-to-end encryption for every transfer and file name. Strongly recommended.", encrypt),
                    Setting("Allow new devices to pair", "Turn off when you're not pairing a new phone.", Switch(c.PairingEnabled, on =>
                    {
                        c.PairingEnabled = on;
                        if (!on) _e.Pairing.ClearAll();
                        _dirty = true;
                    })),
                    Setting("Approve every connection", "Ask here each time a paired device connects.", Switch(v.ConfirmEveryConnection, on => _e.Save(s => s.ConfirmEveryConnection = on))),
                    Setting("Pair again after (days)", "Paired devices must pair again after this many days.", Number(v.TrustDays, 1, 365, x => _e.Save(s => s.TrustDays = x))),
                    Setting("Disconnect when idle (minutes)", "Connections that stay idle this long are closed.", Number(v.IdleMinutes, 1, 1440, x => _e.Save(s => s.IdleMinutes = x))),
                    Setting("Largest encrypted file sent to a phone (MB)", "Encrypted files are unlocked inside the phone's browser, which has limited memory.", Number(v.InPageLimitMb, 16, 2048, x => _e.Save(s => s.InPageLimitMb = x))),
                    Setting("HTTPS", _e.Fingerprint is { } fp ? $"On. Certificate fingerprint (SHA-256): {fp}" : "Also protect the phone page itself. Safari asks you to accept this computer's certificate once.", https),
                    Setting("App PIN", PinEnabled ? "A PIN protects Settings, devices, stopping sharing and turning encryption off." : "Optional: protect Settings, devices and turning encryption off with a PIN.",
                        PinEnabled ? Row(Btn("Change PIN", SetPin), Btn("Remove PIN", async () => { _e.Save(s => s.PinHash = null); await ShowSettings(); })) : Btn("Set a PIN…", SetPin))),

                T("Network", 16, FontWeight.SemiBold),
                Card(
                    Setting("Port", "Change this only if another program uses the same port.", Row(port, Btn("Apply", async () =>
                    {
                        if (port.Value is { } p && (int)p != _e.Config.Value.Port) { _e.Save(s => s.Port = (int)p); await _e.RestartAsync(); _dirty = true; }
                    }))),
                    Setting("Device name", "Shown on your phone.", NameBox())),

                T("Privacy", 16, FontWeight.SemiBold),
                Card(
                    Setting("Local logs", "Kept only on this computer for 7 days.", Row(Btn("Delete logs", async () => { _e.DeleteLogs(); await ShowSettings(); }), Btn("Open folder", () => OpenFolder(_e.Config.LogDir)))),
                    logs,
                    T($"Settings and paired devices are stored encrypted in {_e.Config.DataDir}. Delete that folder to remove everything AirBridge keeps.", 12, opacity: 0.75)),
            },
        };
    }

    TextBox NameBox()
    {
        var box = new TextBox { Text = _e.Config.DeviceName, Width = 220, MaxLength = 40 };
        box.LostFocus += (_, _) =>
        {
            var name = (box.Text ?? "").Trim();
            if (name != _e.Config.DeviceName) _e.Save(s => s.DeviceName = name.Length == 0 ? null : name);
        };
        return box;
    }

    async Task SetPin()
    {
        var pin = await Dialogs.AskPin(this, "Set a PIN", "Choose a PIN of 4 to 8 digits.");
        if (pin is null) return;
        if (!PinProtector.IsValidPin(pin)) { await Dialogs.Info(this, "PIN not set", "The PIN must be 4 to 8 digits."); return; }
        var again = await Dialogs.AskPin(this, "Set a PIN", "Type the same PIN again.");
        if (again != pin) { await Dialogs.Info(this, "PIN not set", "The two PINs didn't match."); return; }
        _e.Save(s => s.PinHash = PinProtector.Hash(pin));
        _unlockedUntil = DateTime.UtcNow.AddMinutes(5);
        await ShowSettings();
    }

    const string SupportEmail = "satyanarayanarajavarma@gmail.com";

    /// <summary>Opens the email app with a new message to the developer (the address is fixed).</summary>
    void Mail(string subject)
    {
        var body = subject == "Bug report"
            ? $"\n\n---\nAirBridge {_e.Config.AppVersion} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})"
            : "";
        OpenUrl($"mailto:{SupportEmail}?subject={Uri.EscapeDataString("AirBridge: " + subject)}&body={Uri.EscapeDataString(body)}");
    }

    static void OpenUrl(string url)
    {
        try
        {
            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(url) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { url }, UseShellExecute = false };
            Process.Start(psi)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception) { /* no email app or opener available */ }
    }

    static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        var opener = OperatingSystem.IsMacOS() ? "open" : OperatingSystem.IsWindows() ? "explorer.exe" : "xdg-open";
        try { Process.Start(new ProcessStartInfo(opener) { ArgumentList = { dir }, UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { /* no file manager available */ }
    }

    // ------------------------------------------------------------------ About

    Control BuildAbout()
    {
        Button Doc(string title, string file) => Btn(title, async () =>
        {
            var path = Path.Combine(_e.Config.LegalRoot, file);
            if (File.Exists(path)) Dialogs.ShowDocument(this, title, await File.ReadAllTextAsync(path));
        });
        return new StackPanel
        {
            Spacing = 14,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                Card(
                    T("AirBridge", 22, FontWeight.Bold),
                    T($"Version {_e.Config.AppVersion}", 13, opacity: 0.8),
                    T("Secure file sharing between your phone and computer over your own Wi-Fi. No cloud, no account, no tracking."),
                    T("Developed by Chekuri Satyanarayana Raja Varma"),
                    new SelectableTextBlock { Text = $"Support: {SupportEmail}\nWebsite: rajavarma.site\nSource code: github.com/chsrajavarma8/AirBridge", FontSize = 13 }),
                T("Support", 16, FontWeight.SemiBold),
                Card(T("Opens your email app with a new message to satyanarayanarajavarma@gmail.com. Nothing is sent automatically.", 13, opacity: 0.8),
                     Row(Btn("Send feedback", () => Mail("Feedback")), Btn("Report a bug", () => Mail("Bug report")), Btn("Suggest a feature", () => Mail("Feature suggestion")))),
                T("Legal", 16, FontWeight.SemiBold),
                Card(Row(Doc("Privacy Policy", "privacy.md"), Doc("Terms and Conditions", "terms.md"), Doc("Cookie Policy", "cookies.md")),
                     Row(Doc("Open-source licenses", "licenses.md"), Doc("About AirBridge", "about.md"))),
            },
        };
    }
}

static class ControlExtensions
{
    public static StackPanel With(this StackPanel panel, IEnumerable<Control> children)
    {
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    public static T Centered<T>(this T c) where T : Control
    {
        c.VerticalAlignment = VerticalAlignment.Center;
        return c;
    }
}
