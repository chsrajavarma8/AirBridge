using AirBridge.Server.Transfers;

namespace AirBridge.Desktop.Models;

public enum ThemeMode { System, Light, Dark }
public enum BackdropKind { Mica, MicaAlt, Acrylic, Solid }

/// <summary>Everything the user can configure. Persisted as JSON in %LOCALAPPDATA%\AirBridge\settings.json.</summary>
public sealed class AppSettings
{
    // A. Appearance
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    /// <summary>#RRGGBB, or null to follow the Windows accent colour.</summary>
    public string? AccentColor { get; set; }
    public BackdropKind Backdrop { get; set; } = BackdropKind.Mica;
    /// <summary>#RRGGBB tint laid over the window background, or null.</summary>
    public string? BackgroundTint { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool RememberWindowPlacement { get; set; } = true;
    public int[]? WindowBounds { get; set; }
    public bool Animations { get; set; } = true;

    // B. Language
    public string Language { get; set; } = "en";

    // C. Files
    public string? DownloadDir { get; set; }
    public bool SenderFolders { get; set; }
    public DuplicateMode Duplicates { get; set; } = DuplicateMode.Rename;
    public bool QuickSave { get; set; }
    public bool OpenFolderAfterSave { get; set; }
    public int BufferKb { get; set; } = 256;
    public int InPageLimitMb { get; set; } = 512;

    // D. Network
    public int Port { get; set; } = 8765;
    public string? DeviceName { get; set; }
    public string ServerName { get; set; } = "AirBridge";
    public string? PreferredInterface { get; set; }

    // E. Security
    public string? PinHash { get; set; }
    /// <summary>Encrypt every transfer end-to-end (default). When on, phones cannot turn encryption off.</summary>
    public bool RequireEncryption { get; set; } = true;
    /// <summary>Ask on the laptop before each new connection from an already-paired phone.</summary>
    public bool ConfirmEveryConnection { get; set; }
    /// <summary>Only accept a paired phone from the network address it paired from.</summary>
    public bool BindToPairedAddress { get; set; } = true;
    /// <summary>A connection with no activity for this long is closed (the phone reconnects automatically).</summary>
    public int IdleMinutes { get; set; } = 30;
    /// <summary>Paired phones must pair again after this many days.</summary>
    public int TrustDays { get; set; } = 30;
    /// <summary>Serve the phone page over HTTPS with this laptop's own certificate.</summary>
    public bool UseHttps { get; set; }

    // F. Startup
    public bool LaunchAtLogin { get; set; }
    public bool StartMinimized { get; set; }
    public bool AutoStartServer { get; set; } = true;
    public bool AutoEnablePairing { get; set; } = true;

    // G. Support. The support email is fixed (not a setting, so it can't be changed or overridden by a
    // saved file); the project website is pre-filled and can be changed in Settings → About.
    public const string SupportEmail = "satyanarayanarajavarma@gmail.com";
    public const string CreatorWebsite = "https://rajavarma.site";
    public string? ProjectWebsite { get; set; } = CreatorWebsite;

    // Internal
    public bool TrayHintShown { get; set; }
}
