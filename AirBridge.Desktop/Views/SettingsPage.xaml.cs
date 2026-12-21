using AirBridge.Desktop.Services;
using AirBridge.Desktop.ViewModels;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace AirBridge.Desktop.Views;

public sealed partial class SettingsPage : Page
{
    static string _lastCategory = "Appearance";
    readonly PinService _pin;
    readonly ShareService _share;

    public Localizer Loc { get; }
    public SettingsViewModel VM { get; }

    public SettingsPage()
    {
        Loc = App.Services.GetRequiredService<Localizer>();
        VM = App.Services.GetRequiredService<SettingsViewModel>();
        _pin = App.Services.GetRequiredService<PinService>();
        _share = App.Services.GetRequiredService<ShareService>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Categories.SelectedItem = Categories.Items.OfType<ListViewItem>().FirstOrDefault(i => (string)i.Tag == _lastCategory) ?? Categories.Items[0];
            _share.Changed += OnShareChanged;
        };
        Unloaded += (_, _) => _share.Changed -= OnShareChanged;
    }

    void OnShareChanged() => DispatcherQueue.TryEnqueue(VM.RefreshNetworkInfo);

    /// <summary>Lets App open a specific category (tray "Connected Devices").</summary>
    public static void Preselect(string category) => _lastCategory = category;

    void Categories_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Categories.SelectedItem is not ListViewItem item) return;
        _lastCategory = (string)item.Tag;
        foreach (var panel in new FrameworkElement[] { AppearancePanel, LanguagePanel, FilesPanel, NetworkPanel, SecurityPanel, StartupPanel, AboutPanel })
            panel.Visibility = panel.Name == _lastCategory + "Panel" ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ChangeView(null, 0, null, true);
        _pin.Touch();
    }

    public static Brush SwatchBrush(string hex) =>
        ThemeService.TryParse(hex, out var c) ? new SolidColorBrush(c) : (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"];

    public static Visibility IsSystemSwatch(string hex) => hex.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void Preset_Click(object sender, RoutedEventArgs e) => VM.ApplyPreset((string)((Button)sender).Tag);

    async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) VM.SetDownloadDir(folder.Path);
    }

    async void StopServer_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Server.StopTitle"], Loc["Server.StopText"], Loc["Server.Stop"])) return;
        await VM.StopServerAsync();
    }

    async void SetPin_Click(object sender, RoutedEventArgs e)
    {
        var pin = await Dialogs.NewPinAsync(XamlRoot, Loc);
        if (pin is null) return;
        _pin.SetPin(pin);
        VM.RaisePin();
    }

    async void RemovePin_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Security.RemovePin"], Loc["Security.RemovePinText"], Loc["Security.RemovePin"])) return;
        _pin.RemovePin();
        VM.RaisePin();
    }

    void QuickSaveTrust_Toggled(object sender, RoutedEventArgs e)
    {
        var t = (ToggleSwitch)sender;
        if (t.Tag is string id) VM.SetQuickSaveAllowed(id, t.IsOn);
    }

    async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not string id) return;
        if (!await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Security.Disconnect"], Loc["Security.DisconnectText"], Loc["Security.Disconnect"])) return;
        VM.Disconnect(id);
    }

    async void DisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Security.DisconnectAll"], Loc["Security.DisconnectText"], Loc["Security.DisconnectAll"])) return;
        VM.DisconnectAll();
    }

    bool _toggleBusy;

    /// <summary>Same rule as the Send card: off only after the PIN (if set) and an explicit warning.</summary>
    async void SecurityEncrypt_Toggled(object sender, RoutedEventArgs e)
    {
        var t = SecurityEncryptToggle;
        if (_toggleBusy || t.IsOn == VM.RequireEncryption) return;
        if (t.IsOn) { VM.SetEncryption(true); return; }
        _toggleBusy = true;
        try
        {
            if (await Dialogs.ConfirmEncryptionOffAsync(XamlRoot, Loc, _pin)) VM.SetEncryption(false);
            else t.IsOn = true;
        }
        finally { _toggleBusy = false; }
    }

    async void Https_Toggled(object sender, RoutedEventArgs e)
    {
        if (_toggleBusy || HttpsToggle.IsOn == VM.UseHttps) return;
        _toggleBusy = true;
        try
        {
            if (HttpsToggle.IsOn && !await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Security.Https"], Loc["Security.HttpsExplain"], Loc["Security.HttpsTurnOn"]))
            {
                HttpsToggle.IsOn = false;
                return;
            }
            await VM.SetHttpsAsync(HttpsToggle.IsOn);
        }
        finally { _toggleBusy = false; }
    }

    async void DeleteLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, Loc, Loc["Support.DeleteLogs"], Loc["Support.DeleteLogsText"], Loc["Support.DeleteLogs"])) return;
        VM.DeleteLogsCommand.Execute(null);
    }

    void Legal_Click(object sender, RoutedEventArgs e) => App.MainWindow?.ShowLegal((string)((FrameworkElement)sender).Tag);
}
