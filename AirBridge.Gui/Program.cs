using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace AirBridge.Gui;

public static class Program
{
    /// <summary>
    /// Opens the AirBridge window. With --terminal (or when there is no graphical session, such as over SSH)
    /// it runs the terminal version instead, with the same engine and commands.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        var noDisplay = OperatingSystem.IsLinux() &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        if (args.Contains("--terminal") || args.Contains("--help") || args.Contains("-h") || args.Contains("--version") || noDisplay)
            return AirBridge.Host.Program.Main(args.Where(a => a != "--terminal").ToArray()).GetAwaiter().GetResult();

        DataDir = ArgValue(args, "--data-dir");
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    internal static string? DataDir { get; private set; }

    static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}

public sealed class App : Application
{
    public override void Initialize()
    {
        Name = "AirBridge";
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Default; // follows the system light/dark setting
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var engine = new Engine(Program.DataDir);
            var window = new MainWindow(engine);
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
