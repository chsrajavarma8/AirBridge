using AirBridge.Server.Security;
using System.Collections.Concurrent;
using AirBridge.Desktop.Services;
using AirBridge.Desktop.ViewModels;
using AirBridge.Desktop.Views;
using AirBridge.Server;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Serilog;
using Serilog.Events;

namespace AirBridge.Desktop;

public partial class App : Application
{
    static App? _instance;
    ServiceProvider? _services;
    DispatcherQueue? _dispatcher;
    TrayService? _tray;
    bool _exiting;
    bool _windowActive;
    readonly HashSet<string> _announcedPairings = [];
    readonly ConcurrentDictionary<string, byte> _revealedBatches = new();

    public static IServiceProvider Services => _instance!._services!;
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        _instance = this;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Log.Error(e.Exception, "Unhandled UI exception");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Warning(e.Exception, "Unobserved task exception"); e.SetObserved(); };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Directory.CreateDirectory(SettingsService.LogDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            // Local files only (no telemetry), rotated daily, 7 kept, scrubbed of paths and account names.
            .WriteTo.File(new ScrubbingFormatter(), Path.Combine(SettingsService.LogDir, "airbridge-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7, fileSizeLimitBytes: 10 * 1024 * 1024, rollOnFileSizeLimit: true)
            .CreateLogger();
        Log.Information("AirBridge {Version} starting", SettingsService.Version);

        var sc = new ServiceCollection();
        sc.AddLogging(b => b.ClearProviders().AddSerilog(dispose: true));
        sc.AddSingleton<SettingsService>();
        sc.AddSingleton<Localizer>();
        sc.AddSingleton<ThemeService>();
        sc.AddSingleton<PinService>();
        sc.AddSingleton<NotificationService>();
        sc.AddSingleton<ShareService>();
        sc.AddSingleton<HomeViewModel>();
        sc.AddSingleton<SettingsViewModel>();
        sc.AddSingleton<TrayService>();
        _services = sc.BuildServiceProvider();

        var settings = Services.GetRequiredService<SettingsService>();
        var loc = Services.GetRequiredService<Localizer>();
        loc.SetLanguage(settings.Value.Language);

        var notifications = Services.GetRequiredService<NotificationService>();
        notifications.Invoked += a => _dispatcher.TryEnqueue(() => OnNotification(a));
        notifications.Register();

        var share = Services.GetRequiredService<ShareService>();
        share.Transfers.Offered += t => _dispatcher.TryEnqueue(() => OnOffered(t));
        share.Transfers.Finished += t => _dispatcher.TryEnqueue(() => OnFinished(t));
        share.Pairing.Changed += () => _dispatcher.TryEnqueue(OnPairingChanged);
        share.Transfers.ConflictResolver = ResolveConflictAsync;

        // Keep the startup entry pointing at this executable (e.g. after an update moved it) – never duplicated.
        if (StartupService.IsEnabled() && !StartupService.IsCurrent()) StartupService.Set(true);

        MainWindow = new MainWindow();
        MainWindow.Activated += (_, e) => _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
        MainWindow.HiddenToTray += () =>
        {
            _windowActive = false;
            if (settings.Value.TrayHintShown || _exiting) return;
            settings.Update(s => s.TrayHintShown = true);
            notifications.Show(loc["Toast.TrayTitle"], loc["Toast.TrayText"]);
        };

        _tray = Services.GetRequiredService<TrayService>();
        _tray.OpenRequested = ShowWindow;
        _tray.SettingsRequested = ShowSettings;
        _tray.DevicesRequested = () => { SettingsPage.Preselect("Security"); ShowSettings(); };
        _tray.StopRequested = StopServerFromTrayAsync;
        _tray.ExitRequested = ExitAsync;
        _tray.Create();

        share.Start();

        // "Start minimized" applies when Windows launches AirBridge at sign-in.
        var fromStartup = Environment.GetCommandLineArgs().Contains(StartupService.MinimizedArg);
        if (!(fromStartup && settings.Value.StartMinimized)) MainWindow.Activate();
    }

    public static void OnRedirectedActivation(bool exit)
    {
        var app = _instance;
        if (app?._dispatcher is null) return;
        if (exit) app._dispatcher.TryEnqueue(() => _ = app.ExitAsync());
        else app._dispatcher.TryEnqueue(app.ShowWindow);
    }

    void ShowWindow() => MainWindow?.ShowAndActivate();

    void ShowSettings()
    {
        ShowWindow();
        MainWindow?.ShowSettings();
    }

    bool UserIsLooking => MainWindow is { IsShown: true } && _windowActive;

    /// <summary>
    /// Tray "Stop Sharing" (panic): stopping is always the safe direction, so no PIN is asked.
    /// It ends every connection and transfer and stops the server.
    /// </summary>
    Task StopServerFromTrayAsync() => Services.GetRequiredService<ShareService>().StopSharingAsync();

    // ------------------------------------------------------------------ events → notifications

    void OnPairingChanged()
    {
        var share = Services.GetRequiredService<ShareService>();
        var loc = Services.GetRequiredService<Localizer>();
        foreach (var p in share.Pairing.List().Where(p => p.Status == PairingStatus.Pending))
        {
            if (!_announcedPairings.Add(p.Id)) continue;
            if (!UserIsLooking)
                Services.GetRequiredService<NotificationService>().Show(loc["Toast.PairTitle"], loc.F("Toast.PairText", p.DeviceName), "open");
        }
    }

    void OnOffered(IReadOnlyList<TransferInfo> batch)
    {
        if (batch.Count == 0 || batch[0].Direction != TransferDirection.ToDesktop) return;
        var loc = Services.GetRequiredService<Localizer>();
        var n = Services.GetRequiredService<NotificationService>();
        var first = batch[0];
        var size = TransferManager.FormatBytes(batch.Sum(t => t.Size));
        var body = batch.Count == 1 ? $"{first.Name} ({size})" : loc.F("Toast.OfferMany", batch.Count, size);
        if (first.Status == TransferStatus.Waiting)
        {
            if (!UserIsLooking)
                n.Show(loc.F("Toast.OfferTitle", first.DeviceName), body, "open",
                    new Dictionary<string, string> { ["batch"] = first.BatchId },
                    (loc["Offer.Accept"], "accept"), (loc["Offer.Reject"], "reject"));
        }
        else if (!UserIsLooking)
        {
            n.Show(loc.F("Toast.QuickSaveTitle", first.DeviceName), body); // Quick Save: auto-accepted
        }
    }

    void OnFinished(TransferInfo t)
    {
        if (t.Direction != TransferDirection.ToDesktop) return;
        var loc = Services.GetRequiredService<Localizer>();
        var settings = Services.GetRequiredService<SettingsService>();
        var n = Services.GetRequiredService<NotificationService>();
        if (t.Status == TransferStatus.Completed && t.LocalPath is { } path)
        {
            Services.GetRequiredService<HomeViewModel>().ShowSaved(loc.F("Saved.Text", t.Name, Path.GetDirectoryName(path)));
            if (!UserIsLooking)
                n.Show(loc["Saved.Title"], loc.F("Saved.Text", t.Name, Path.GetDirectoryName(path)), "reveal",
                    new Dictionary<string, string> { ["path"] = path }, (loc["Transfer.ShowInFolder"], "reveal"));
            if (settings.Value.OpenFolderAfterSave && _revealedBatches.TryAdd(t.BatchId, 0))
                Shell.Reveal(path);
        }
        else if (t.Status == TransferStatus.Failed && !UserIsLooking)
        {
            n.Show(loc["Toast.FailedTitle"], $"{t.Name}: {t.Message}");
        }
    }

    void OnNotification(IDictionary<string, string> args)
    {
        var share = Services.GetRequiredService<ShareService>();
        args.TryGetValue("action", out var action);
        switch (action)
        {
            case "accept" or "reject" when args.TryGetValue("batch", out var batch):
                foreach (var t in share.Transfers.List().Where(t => t.BatchId == batch && t.Status == TransferStatus.Waiting && t.Direction == TransferDirection.ToDesktop))
                {
                    if (action == "accept") share.Transfers.AcceptIncoming(t.Id);
                    else share.Transfers.RejectIncoming(t.Id);
                }
                break;
            case "reveal" when args.TryGetValue("path", out var path) && File.Exists(path)
                               && Path.GetFullPath(path).StartsWith(Path.GetFullPath(Services.GetRequiredService<SettingsService>().DownloadDir), StringComparison.OrdinalIgnoreCase):
                Shell.Reveal(path);
                break;
            default:
                ShowWindow();
                break;
        }
    }

    Task<ConflictChoice> ResolveConflictAsync(ConflictRequest req)
    {
        var tcs = new TaskCompletionSource<ConflictChoice>();
        _dispatcher!.TryEnqueue(async () =>
        {
            try
            {
                ShowWindow();
                await Task.Delay(100);
                var root = MainWindow?.DialogRoot;
                tcs.TrySetResult(root is null ? ConflictChoice.KeepBoth
                    : await Dialogs.ConflictAsync(root, Services.GetRequiredService<Localizer>(), req));
            }
            catch (Exception e)
            {
                Log.Warning(e, "Conflict dialog failed");
                tcs.TrySetResult(ConflictChoice.KeepBoth);
            }
        });
        return tcs.Task;
    }

    // ------------------------------------------------------------------ exit

    /// <summary>
    /// Exit AirBridge: refuse new connections, end sessions' live connections and transfers,
    /// stop the server, release the tray icon and notifications, flush settings and logs.
    /// </summary>
    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Information("Exiting");
        MainWindow?.SavePlacement();
        _tray?.Dispose();
        var settings = Services.GetRequiredService<SettingsService>();
        settings.Flush();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Services.GetRequiredService<ShareService>().DisposeAsync().AsTask().WaitAsync(cts.Token);
        }
        catch (Exception e) { Log.Warning(e, "Shutdown was not clean"); }
        Services.GetRequiredService<NotificationService>().Dispose();
        if (MainWindow is not null)
        {
            MainWindow.AllowClose = true;
            MainWindow.Close();
        }
        await Log.CloseAndFlushAsync();
        _services?.Dispose();
        Exit();
    }
}
