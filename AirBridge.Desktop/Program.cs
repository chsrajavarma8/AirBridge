using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace AirBridge.Desktop;

public static class Program
{
    public const string ExitArg = "--exit";

    /// <summary>
    /// Single instance: a second launch (Start menu, startup entry, toast click) hands its
    /// activation to the running AirBridge, which shows its window, and then exits.
    /// "AirBridge.exe --exit" asks the running instance to shut down cleanly (used by the uninstaller).
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // A separate data folder (automated tests) is a separate instance.
        var dataDir = Environment.GetEnvironmentVariable("AIRBRIDGE_DATA_DIR");
        var key = string.IsNullOrEmpty(dataDir)
            ? "AirBridge.Main"
            : "AirBridge.Main." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToLowerInvariant())))[..16];
        var main = AppInstance.FindOrRegisterForKey(key);
        if (!main.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            main.RedirectActivationToAsync(activation).AsTask().Wait(TimeSpan.FromSeconds(5));
            return 0;
        }
        if (args.Contains(ExitArg)) return 0; // nothing running to exit

        // Lets the installer/uninstaller see that AirBridge is running (Inno Setup AppMutex).
        using var running = string.IsNullOrEmpty(dataDir) ? new Mutex(false, "AirBridge.Running") : null;

        main.Activated += (_, e) =>
        {
            var arguments = e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch ? launch.Arguments ?? "" : "";
            App.OnRedirectedActivation(arguments.Contains(ExitArg));
        };

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }
}
