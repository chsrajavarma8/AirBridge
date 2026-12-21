using AirBridge.Desktop.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace AirBridge.Desktop.Views;

/// <summary>x:Bind helper functions.</summary>
public static class Conv
{
    /// <summary>For DataTemplates: <c>{x:Bind local:Conv.Loc.S['Key'], Mode=OneWay}</c> updates on language change.</summary>
    public static Localizer Loc => App.Services.GetRequiredService<Localizer>();

    public static bool Not(bool b) => !b;
    public static Visibility VisNot(bool b) => b ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility VisNot2(bool a, bool b) => a || b ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility VisAndNot(bool a, bool b) => a && !b ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisStr(string? s) => string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;
    public static bool HasText(string? s) => !string.IsNullOrEmpty(s);
    public static string LockGlyph(bool locked) => locked ? "\uE72E" : "\uE785";

    static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public static Brush StatusBrush(bool good) => Res(good ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");

    public static string TransferGlyph(string glyph, bool done, bool failed) => done ? "\uE73E" : failed ? "\uE783" : glyph;

    public static Brush TransferBrush(bool done, bool failed) =>
        Res(done ? "SystemFillColorSuccessBrush" : failed ? "SystemFillColorCriticalBrush" : "AccentTextFillColorPrimaryBrush");
}

public sealed partial class PassThroughConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, string language) => value;
    public object? ConvertBack(object? value, Type targetType, object parameter, string language) => value;
}
