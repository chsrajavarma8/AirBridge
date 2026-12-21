using System.ComponentModel;
using AirBridge.Desktop.Services;
using AirBridge.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace AirBridge.Desktop.Views;

public sealed partial class MainWindow : Window
{
    readonly SettingsService _settings;
    readonly ThemeService _theme;
    readonly PinService _pin;

    public Localizer Loc { get; }
    public HomeViewModel Home { get; }

    /// <summary>Set by App when the user chose Exit – then closing really closes.</summary>
    public bool AllowClose { get; set; }

    public event Action? HiddenToTray;

    public MainWindow()
    {
        Loc = App.Services.GetRequiredService<Localizer>();
        Home = App.Services.GetRequiredService<HomeViewModel>();
        _settings = App.Services.GetRequiredService<SettingsService>();
        _theme = App.Services.GetRequiredService<ThemeService>();
        _pin = App.Services.GetRequiredService<PinService>();
        InitializeComponent();

        Title = "AirBridge";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AirBridge.ico"));
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.PreferredMinimumWidth = 720;
            op.PreferredMinimumHeight = 560;
        }
        RestorePlacement();

        _theme.Attach(this, Root, TintBrush);
        Root.ActualThemeChanged += (_, _) => { _theme.ApplyTheme(); UpdateStatus(); };
        Home.PropertyChanged += OnHomeChanged;
        UpdateStatus();
        Root.Loaded += (_, _) => UpdateCaptionInset();
        AppWindow.Changed += (_, e) => { if (e.DidSizeChange) UpdateCaptionInset(); };

        // Closing the window keeps AirBridge running in the notification area.
        AppWindow.Closing += (_, e) =>
        {
            if (AllowClose) return;
            e.Cancel = true;
            HideToTray();
        };

        ContentFrame.Navigated += (_, _) =>
        {
            BackButton.Visibility = ContentFrame.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
            SettingsButton.Visibility = ContentFrame.Content is SettingsPage ? Visibility.Collapsed : Visibility.Visible;
        };
        ContentFrame.Navigate(typeof(HomePage), null, new SuppressNavigationTransitionInfo());
    }

    void UpdateCaptionInset()
    {
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        CaptionSpace.Width = new GridLength(Math.Max(0, AppWindow.TitleBar.RightInset / scale));
    }

    void OnHomeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HomeViewModel.Kind) or nameof(HomeViewModel.StatusText) or "") UpdateStatus();
    }

    void UpdateStatus()
    {
        var key = Home.Kind switch
        {
            ConnectionKind.Connected => "StatusGoodBrush",
            ConnectionKind.Waiting or ConnectionKind.Starting => "StatusWarnBrush",
            ConnectionKind.NoNetwork or ConnectionKind.Error => "StatusBadBrush",
            _ => "StatusIdleBrush",
        };
        StatusDot.Fill = Root.Resources.TryGetValue(key, out var b) ? (Brush)b : (Brush)Application.Current.Resources[key];
    }

    NavigationTransitionInfo Transition => _theme.AnimationsEnabled
        ? new DrillInNavigationTransitionInfo()
        : new SuppressNavigationTransitionInfo();

    public async void ShowSettings()
    {
        if (ContentFrame.Content is SettingsPage) return;
        if (!await Dialogs.EnsureUnlockedAsync(Root.XamlRoot, Loc, _pin)) return;
        ContentFrame.Navigate(typeof(SettingsPage), null, Transition);
    }

    public void ShowLegal(string doc) => ContentFrame.Navigate(typeof(LegalPage), doc, Transition);

    public void ShowHome()
    {
        while (ContentFrame.CanGoBack) ContentFrame.GoBack(new SuppressNavigationTransitionInfo());
    }

    void Settings_Click(object sender, RoutedEventArgs e) => ShowSettings();

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack(Transition);
    }

    public XamlRoot? DialogRoot => Root.XamlRoot;

    public void ShowAndActivate()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } op) op.Restore();
        Activate();
        Native.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    public bool IsShown => AppWindow.IsVisible;

    public void HideToTray()
    {
        SavePlacement();
        _pin.Lock();
        ShowHome();
        AppWindow.Hide();
        HiddenToTray?.Invoke();
    }

    public void SavePlacement()
    {
        if (!_settings.Value.RememberWindowPlacement) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored }) return;
        var p = AppWindow.Position;
        var s = AppWindow.Size;
        _settings.Update(x => x.WindowBounds = [p.X, p.Y, s.Width, s.Height]);
    }

    void RestorePlacement()
    {
        if (_settings.Value.RememberWindowPlacement && _settings.Value.WindowBounds is [var x, var y, var w, var h] && w > 300 && h > 300)
        {
            var area = DisplayArea.GetFromRect(new RectInt32(x, y, w, h), DisplayAreaFallback.None);
            if (area is not null)
            {
                AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
                return;
            }
        }
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var scale = Native.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var width = (int)(1120 * scale);
        var height = (int)(800 * scale);
        width = Math.Min(width, display.WorkArea.Width);
        height = Math.Min(height, display.WorkArea.Height);
        AppWindow.MoveAndResize(new RectInt32(
            display.WorkArea.X + (display.WorkArea.Width - width) / 2,
            display.WorkArea.Y + (display.WorkArea.Height - height) / 2, width, height));
    }
}

static partial class Native
{
    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hwnd);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);
}
