using AirBridge.Desktop.Services;
using AirBridge.Server.Security;
using AirBridge.Server.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace AirBridge.Desktop.Views;

/// <summary>Content dialogs. WinUI allows one open dialog per window, so they are serialized.</summary>
public static class Dialogs
{
    static readonly SemaphoreSlim Gate = new(1, 1);

    static async Task<ContentDialogResult> ShowAsync(ContentDialog d, XamlRoot root, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            d.XamlRoot = root;
            d.Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
            if (root.Content is FrameworkElement fe) d.RequestedTheme = fe.ActualTheme;
            using var reg = ct.Register(() => d.DispatcherQueue.TryEnqueue(d.Hide));
            return await d.ShowAsync();
        }
        finally { Gate.Release(); }
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, Localizer loc, string title, string text, string primary)
    {
        var d = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = loc["Common.Cancel"],
            DefaultButton = ContentDialogButton.Close,
        };
        return await ShowAsync(d, root) == ContentDialogResult.Primary;
    }

    public static Task MessageAsync(XamlRoot root, Localizer loc, string title, string text) =>
        ShowAsync(new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = loc["Common.Ok"],
        }, root);

    static PasswordBox PinBox(string header) => new()
    {
        Header = header,
        MaxLength = 8,
        InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.NumericPin) } },
        Width = 260,
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// <summary>Returns true if no PIN is set, the app is already unlocked, or the user enters the right PIN.</summary>
    public static async Task<bool> EnsureUnlockedAsync(XamlRoot? root, Localizer loc, PinService pin)
    {
        if (pin.IsUnlocked) { pin.Touch(); return true; }
        if (root is null) return false;
        var box = PinBox(loc["Pin.Enter"]);
        box.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.AutomationIdProperty, "PinBox");
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var d = new ContentDialog
        {
            Title = loc["Pin.Title"],
            Content = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = loc["Pin.Prompt"], TextWrapping = TextWrapping.Wrap }, box, error } },
            PrimaryButtonText = loc["Pin.Unlock"],
            CloseButtonText = loc["Common.Cancel"],
            DefaultButton = ContentDialogButton.Primary,
        };
        var ok = false;
        d.PrimaryButtonClick += (_, e) =>
        {
            var locked = pin.LockoutRemaining;
            if (locked > TimeSpan.Zero)
            {
                error.Text = loc.F("Pin.Locked", Math.Ceiling(locked.TotalSeconds));
                e.Cancel = true;
                return;
            }
            if (pin.TryUnlock(box.Password)) { ok = true; return; }
            locked = pin.LockoutRemaining;
            error.Text = locked > TimeSpan.Zero ? loc.F("Pin.Locked", Math.Ceiling(locked.TotalSeconds)) : loc["Pin.Wrong"];
            box.Password = "";
            e.Cancel = true;
        };
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) e.Handled = false; };
        await ShowAsync(d, root);
        return ok;
    }

    /// <summary>
    /// Turning encryption off: the PIN (if set) and an explicit warning are both required.
    /// Returns true only if the user confirmed.
    /// </summary>
    public static async Task<bool> ConfirmEncryptionOffAsync(XamlRoot root, Localizer loc, PinService pin)
    {
        if (!await EnsureUnlockedAsync(root, loc, pin)) return false;
        return await ConfirmAsync(root, loc, loc["Encrypt.OffTitle"], loc["Encrypt.OffWarning"], loc["Encrypt.OffConfirm"]);
    }

    /// <summary>Asks for a new PIN twice. Returns the PIN or null if cancelled.</summary>
    public static async Task<string?> NewPinAsync(XamlRoot root, Localizer loc)
    {
        var a = PinBox(loc["Pin.New"]);
        var b = PinBox(loc["Pin.Repeat"]);
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var d = new ContentDialog
        {
            Title = loc["Pin.SetTitle"],
            Content = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = loc["Pin.Rules"], TextWrapping = TextWrapping.Wrap }, a, b, error } },
            PrimaryButtonText = loc["Common.Save"],
            CloseButtonText = loc["Common.Cancel"],
            DefaultButton = ContentDialogButton.Primary,
        };
        string? result = null;
        d.PrimaryButtonClick += (_, e) =>
        {
            if (!PinProtector.IsValidPin(a.Password)) { error.Text = loc["Pin.Rules"]; e.Cancel = true; return; }
            if (a.Password != b.Password) { error.Text = loc["Pin.Mismatch"]; e.Cancel = true; return; }
            result = a.Password;
        };
        await ShowAsync(d, root);
        return result;
    }

    /// <summary>"A file with this name already exists" – Replace / Keep both / Skip. Times out to Keep both.</summary>
    public static async Task<ConflictChoice> ConflictAsync(XamlRoot root, Localizer loc, ConflictRequest req)
    {
        var d = new ContentDialog
        {
            Title = loc["Conflict.Title"],
            Content = new TextBlock
            {
                Text = loc.F("Conflict.Text", req.Transfer.DeviceName, Path.GetFileName(req.ExistingPath), Path.GetDirectoryName(req.ExistingPath)),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = loc["Conflict.Replace"],
            SecondaryButtonText = loc["Conflict.KeepBoth"],
            CloseButtonText = loc["Conflict.Skip"],
            DefaultButton = ContentDialogButton.Secondary,
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            return await ShowAsync(d, root, timeout.Token) switch
            {
                ContentDialogResult.Primary => ConflictChoice.Replace,
                ContentDialogResult.Secondary => ConflictChoice.KeepBoth,
                _ when timeout.IsCancellationRequested => ConflictChoice.KeepBoth,
                _ => ConflictChoice.Skip,
            };
        }
        catch (OperationCanceledException) { return ConflictChoice.KeepBoth; }
    }
}
