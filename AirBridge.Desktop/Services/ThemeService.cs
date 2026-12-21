using AirBridge.Desktop.Models;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace AirBridge.Desktop.Services;

/// <summary>Applies theme, accent colour, backdrop, background tint, window options and animation preference.</summary>
public sealed class ThemeService
{
    static readonly string[] AccentKeys =
        ["SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
         "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3"];

    public static readonly (string Key, string Hex)[] Presets =
    [
        ("Accent.Windows", ""), ("Accent.Blue", "#0F6CBD"), ("Accent.Teal", "#038387"), ("Accent.Green", "#107C10"),
        ("Accent.Violet", "#8764B8"), ("Accent.Rose", "#C239B3"), ("Accent.Red", "#D13438"), ("Accent.Amber", "#CA5010"),
        ("Accent.Graphite", "#4C4A48"),
    ];

    readonly SettingsService _settings;
    readonly UISettings _ui = new();
    readonly Dictionary<string, Color> _systemAccent = [];
    Window? _window;
    FrameworkElement? _root;
    SolidColorBrush? _tintBrush;

    public event Action? AnimationsChanged;

    public ThemeService(SettingsService settings)
    {
        _settings = settings;
        foreach (var k in AccentKeys)
            if (Application.Current.Resources.TryGetValue(k, out var v) && v is Color c) _systemAccent[k] = c;
        _ui.AnimationsEnabledChanged += (_, _) => AnimationsChanged?.Invoke();
    }

    /// <summary>User setting AND the Windows "Animation effects" accessibility option.</summary>
    public bool AnimationsEnabled => _settings.Value.Animations && _ui.AnimationsEnabled;
    public bool SystemAnimationsEnabled => _ui.AnimationsEnabled;

    public void Attach(Window window, FrameworkElement root, SolidColorBrush tintBrush)
    {
        _window = window;
        _root = root;
        _tintBrush = tintBrush;
        ApplyAll();
    }

    public void ApplyAll()
    {
        ApplyAccent();
        ApplyTheme();
        ApplyBackdrop();
        ApplyTint();
        ApplyWindowOptions();
        AnimationsChanged?.Invoke();
    }

    public ElementTheme EffectiveTheme => _settings.Value.Theme switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => Application.Current.RequestedTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light,
    };

    public void ApplyTheme()
    {
        if (_root is null || _window is null) return;
        _root.RequestedTheme = _settings.Value.Theme switch
        {
            ThemeMode.Light => ElementTheme.Light,
            ThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        var dark = _root.ActualTheme == ElementTheme.Dark;
        var tb = _window.AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(255, 150, 150, 150) : Color.FromArgb(255, 120, 120, 120);
        tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
        tb.ButtonPressedBackgroundColor = dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0);
    }

    public void ApplyAccent()
    {
        var res = Application.Current.Resources;
        if (TryParse(_settings.Value.AccentColor, out var c))
        {
            res["SystemAccentColor"] = c;
            res["SystemAccentColorLight1"] = Mix(c, Colors.White, 0.20);
            res["SystemAccentColorLight2"] = Mix(c, Colors.White, 0.40);
            res["SystemAccentColorLight3"] = Mix(c, Colors.White, 0.60);
            res["SystemAccentColorDark1"] = Mix(c, Colors.Black, 0.20);
            res["SystemAccentColorDark2"] = Mix(c, Colors.Black, 0.40);
            res["SystemAccentColorDark3"] = Mix(c, Colors.Black, 0.60);
        }
        else
        {
            foreach (var (k, v) in _systemAccent) res[k] = v;
        }
        RefreshThemeResources();
    }

    /// <summary>Theme resources are resolved when the theme changes; flipping it forces a re-read of the new accent.</summary>
    void RefreshThemeResources()
    {
        if (_root is null) return;
        var requested = _root.RequestedTheme;
        _root.RequestedTheme = _root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        _root.RequestedTheme = requested;
    }

    public void ApplyBackdrop()
    {
        if (_window is null) return;
        _window.SystemBackdrop = _settings.Value.Backdrop switch
        {
            BackdropKind.Mica when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.Base },
            BackdropKind.MicaAlt when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.BaseAlt },
            BackdropKind.Acrylic when DesktopAcrylicController.IsSupported() => new DesktopAcrylicBackdrop(),
            BackdropKind.Solid => null,
            _ => DesktopAcrylicController.IsSupported() ? new DesktopAcrylicBackdrop() : null,
        };
        if (_root is Microsoft.UI.Xaml.Controls.Panel p)
        {
            if (_window.SystemBackdrop is null)
                p.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
            else
                p.Background = new SolidColorBrush(Colors.Transparent);
        }
    }

    public void ApplyTint()
    {
        if (_tintBrush is null) return;
        if (TryParse(_settings.Value.BackgroundTint, out var c))
        {
            _tintBrush.Color = c;
            _tintBrush.Opacity = 0.12;
        }
        else _tintBrush.Opacity = 0;
    }

    public void ApplyWindowOptions()
    {
        if (_window?.AppWindow.Presenter is OverlappedPresenter op) op.IsAlwaysOnTop = _settings.Value.AlwaysOnTop;
    }

    public static bool TryParse(string? hex, out Color c)
    {
        c = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var h = hex.TrimStart('#');
        if (h.Length != 6 || !uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var v)) return false;
        c = Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    static Color Mix(Color a, Color b, double t) => Color.FromArgb(255,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
