using AirBridge.Desktop.Services;
using AirBridge.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace AirBridge.Desktop.Views;

public sealed partial class HomePage : Page
{
    readonly ThemeService _theme;
    Storyboard? _pulse;

    public Localizer Loc { get; }
    public HomeViewModel Home { get; }

    public HomePage()
    {
        Loc = App.Services.GetRequiredService<Localizer>();
        Home = App.Services.GetRequiredService<HomeViewModel>();
        _theme = App.Services.GetRequiredService<ThemeService>();
        InitializeComponent();
        Loaded += (_, _) => { ApplyAnimations(); _theme.AnimationsChanged += ApplyAnimationsOnUi; };
        Unloaded += (_, _) => { _theme.AnimationsChanged -= ApplyAnimationsOnUi; _pulse?.Stop(); };
    }

    void ApplyAnimationsOnUi() => DispatcherQueue.TryEnqueue(ApplyAnimations);

    /// <summary>Subtle motion only when both the app setting and Windows' "Animation effects" allow it.</summary>
    void ApplyAnimations()
    {
        RightTransitions.Clear();
        _pulse?.Stop();
        if (!_theme.AnimationsEnabled)
        {
            PulseScale.ScaleX = PulseScale.ScaleY = 1;
            return;
        }
        RightTransitions.Add(new RepositionThemeTransition());
        RightTransitions.Add(new EntranceThemeTransition { FromVerticalOffset = 12, IsStaggeringEnabled = false });
        _pulse = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        foreach (var prop in new[] { "ScaleX", "ScaleY" })
        {
            var a = new DoubleAnimation { From = 0.6, To = 1.8, Duration = TimeSpan.FromSeconds(1.6), EasingFunction = new SineEase() };
            Storyboard.SetTarget(a, PulseScale);
            Storyboard.SetTargetProperty(a, prop);
            _pulse.Children.Add(a);
        }
        var fade = new DoubleAnimation { From = 0.45, To = 0, Duration = TimeSpan.FromSeconds(1.6) };
        Storyboard.SetTarget(fade, PulseRing);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _pulse.Children.Add(fade);
        _pulse.Begin();
    }

    bool _encryptBusy;

    /// <summary>Encrypt switch: turning it on is immediate; turning it off needs the PIN (if set) and a warning.</summary>
    async void Encrypt_Toggled(object sender, RoutedEventArgs e)
    {
        if (_encryptBusy || EncryptToggle.IsOn == Home.EncryptionOn) return;
        if (EncryptToggle.IsOn) { Home.SetEncryption(true); return; }
        _encryptBusy = true;
        try
        {
            var ok = await Dialogs.ConfirmEncryptionOffAsync(XamlRoot, Loc, App.Services.GetRequiredService<PinService>());
            if (ok) Home.SetEncryption(false);
            else EncryptToggle.IsOn = true;
        }
        finally { _encryptBusy = false; }
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        Home.CopyUrlCommand.Execute(null);
        CopyIcon.Glyph = "\uE73E";
        CopyText.Text = Loc["Home.Copied"];
        await Task.Delay(1600);
        CopyIcon.Glyph = "\uE8C8";
        CopyText.Text = Loc["Home.Copy"];
    }

    // ------------------------------------------------------------------ send files

    void Drop_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems) || !Home.IsConnected) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = Loc["Send.DropCaption"];
        DropZone.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
    }

    void Drop_DragLeave(object sender, DragEventArgs e) =>
        DropZone.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ControlStrongStrokeColorDefaultBrush"];

    async void Drop_Drop(object sender, DragEventArgs e)
    {
        Drop_DragLeave(sender, e);
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        Home.SendFiles(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
    }

    Microsoft.UI.WindowId WindowId => App.MainWindow!.AppWindow.Id;

    async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 }) Home.SendFiles(files.Select(f => f.Path).ToList());
    }

    async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) Home.SendFiles([folder.Path]);
    }
}
