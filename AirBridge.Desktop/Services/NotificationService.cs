using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AirBridge.Desktop.Services;

/// <summary>Windows toast notifications (Windows App SDK). Button clicks come back through <see cref="Invoked"/>.</summary>
public sealed class NotificationService(ILogger<NotificationService> log) : IDisposable
{
    bool _registered;

    /// <summary>Arguments of the clicked toast or button (always includes "action").</summary>
    public event Action<IDictionary<string, string>>? Invoked;

    public void Register()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => Invoked?.Invoke(e.Arguments);
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception e) { log.LogWarning(e, "Notifications unavailable"); }
    }

    public void Show(string title, string body, string action = "open", IReadOnlyDictionary<string, string>? args = null,
        params (string Label, string Action)[] buttons)
    {
        if (!_registered) return;
        try
        {
            var b = new AppNotificationBuilder().AddArgument("action", action).AddText(title).AddText(body);
            if (args is not null) foreach (var (k, v) in args) b.AddArgument(k, v);
            foreach (var (label, act) in buttons)
            {
                var btn = new AppNotificationButton(label).AddArgument("action", act);
                if (args is not null) foreach (var (k, v) in args) btn.AddArgument(k, v);
                b.AddButton(btn);
            }
            AppNotificationManager.Default.Show(b.BuildNotification());
        }
        catch (Exception e) { log.LogWarning(e, "Notification failed"); }
    }

    public void Dispose()
    {
        if (!_registered) return;
        try { AppNotificationManager.Default.Unregister(); } catch { }
        _registered = false;
    }
}
