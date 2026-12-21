using AirBridge.Desktop.ViewModels;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.Desktop.Services;

/// <summary>
/// Notification-area icon. The icon itself shows the state (green = sharing, blue = a phone is
/// connected, grey = stopped, red = error / no network). Menu: Open, Server Status, Start/Stop Server,
/// Connected Devices, Settings, Exit.
/// </summary>
public sealed class TrayService : IDisposable
{
    readonly ShareService _share;
    readonly Localizer _loc;
    readonly HomeViewModel _home;
    readonly DispatcherQueue _dispatcher;
    readonly Dictionary<ConnectionKind, System.Drawing.Icon> _icons = [];
    TaskbarIcon? _icon;
    MenuFlyoutItem _open = null!, _status = null!, _start = null!, _stop = null!, _settings = null!, _exit = null!;
    MenuFlyoutSubItem _devices = null!;
    ConnectionKind? _shownKind;

    public Action? OpenRequested { get; set; }
    public Action? SettingsRequested { get; set; }
    public Action? DevicesRequested { get; set; }
    public Func<Task>? StopRequested { get; set; }
    public Func<Task>? ExitRequested { get; set; }

    public TrayService(ShareService share, Localizer loc, HomeViewModel home)
    {
        _share = share;
        _loc = loc;
        _home = home;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        string Ico(string n) => Path.Combine(AppContext.BaseDirectory, "Assets", n + ".ico");
        var running = new System.Drawing.Icon(Ico("TrayRunning"));
        var error = new System.Drawing.Icon(Ico("TrayError"));
        _icons[ConnectionKind.Waiting] = running;
        _icons[ConnectionKind.Starting] = running;
        _icons[ConnectionKind.Connected] = new System.Drawing.Icon(Ico("TrayConnected"));
        _icons[ConnectionKind.Stopped] = new System.Drawing.Icon(Ico("TrayStopped"));
        _icons[ConnectionKind.NoNetwork] = error;
        _icons[ConnectionKind.Error] = error;
    }

    public void Create()
    {
        _open = new MenuFlyoutItem { Command = new RelayCommand(() => OpenRequested?.Invoke()) };
        _status = new MenuFlyoutItem { IsEnabled = false };
        _start = new MenuFlyoutItem { Command = new AsyncRelayCommand(() => _share.StartServerAsync()) };
        _stop = new MenuFlyoutItem { Command = new AsyncRelayCommand(() => StopRequested?.Invoke() ?? Task.CompletedTask) };
        _devices = new MenuFlyoutSubItem();
        _settings = new MenuFlyoutItem { Command = new RelayCommand(() => SettingsRequested?.Invoke()) };
        _exit = new MenuFlyoutItem { Command = new AsyncRelayCommand(() => ExitRequested?.Invoke() ?? Task.CompletedTask) };
        var menu = new MenuFlyout();
        menu.Items.Add(_open);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_status);
        menu.Items.Add(_start);
        menu.Items.Add(_stop);
        menu.Items.Add(_devices);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_settings);
        menu.Items.Add(_exit);

        _icon = new TaskbarIcon
        {
            ContextMenuMode = ContextMenuMode.PopupMenu,
            ContextFlyout = menu,
            NoLeftClickDelay = true,
            LeftClickCommand = new RelayCommand(() => OpenRequested?.Invoke()),
        };
        _icon.ForceCreate(enablesEfficiencyMode: false); // efficiency mode would throttle transfers in the background
        _share.Changed += () => _dispatcher.TryEnqueue(Update);
        _loc.PropertyChanged += (_, _) => Update();
        Update();
    }

    public void Update()
    {
        if (_icon is null) return;
        _home.Refresh();
        var kind = _home.Kind;
        if (_shownKind != kind)
        {
            _icon.UpdateIcon(_icons[kind]);
            _shownKind = kind;
        }
        var status = _share.Server.Status;
        var url = _share.Url;
        _icon.ToolTipText = $"AirBridge – {_home.StatusText}" + (url is null ? "" : $"\n{url}");
        _open.Text = _loc["Tray.Open"];
        _status.Text = _loc["Tray.Status"] + ": " + (status.Running ? $"{_home.ServerStatusText} ({url ?? $"port {status.Port}"})" : _home.ServerStatusText);
        _start.Text = _loc["Tray.Start"];
        _start.IsEnabled = !status.Running && !status.Starting;
        _stop.Text = _loc["Tray.Stop"];
        _stop.IsEnabled = status.Running;
        _settings.Text = _loc["Tray.Settings"];
        _exit.Text = _loc["Tray.Exit"];

        var devices = _share.Devices;
        var connected = devices.Count(d => d.Connected);
        _devices.Text = $"{_loc["Tray.Devices"]} ({connected})";
        _devices.Items.Clear();
        if (devices.Count == 0) _devices.Items.Add(new MenuFlyoutItem { Text = _loc["Tray.NoDevices"], IsEnabled = false });
        foreach (var d in devices)
            _devices.Items.Add(new MenuFlyoutItem
            {
                Text = $"{d.Name} – {(d.Connected ? _loc["Device.Connected"] : _loc["Device.Offline"])}",
                Command = new RelayCommand(() => DevicesRequested?.Invoke()),
            });
    }

    public void Dispose()
    {
        _icon?.Dispose();
        _icon = null;
        foreach (var i in _icons.Values.Distinct()) i.Dispose();
    }
}
