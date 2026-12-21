using AirBridge.Server.Transfers;

namespace AirBridge.Server.Services;

/// <summary>Live configuration supplied by the host (the desktop app's settings).</summary>
public interface IServerConfig : ITransferConfig
{
    /// <summary>Laptop name shown on phones.</summary>
    string DeviceName { get; }
    string ServerName { get; }
    long InPageDownloadLimit { get; }
    /// <summary>UI language code (en, te, hi) – phones follow the laptop.</summary>
    string Language { get; }
    /// <summary>Folder holding the built phone web app (index.html + assets).</summary>
    string WebRoot { get; }
    /// <summary>Folder holding privacy / terms / cookies / licenses markdown.</summary>
    string LegalRoot { get; }
    string AppVersion { get; }
    /// <summary>When false, new pairing requests are refused (already-paired devices keep working).</summary>
    bool PairingEnabled { get; }
    /// <summary>File contents are always end-to-end encrypted, whatever the phone prefers.</summary>
    bool RequireEncryption { get; }
    /// <summary>Every new connection, even from a trusted device, waits for approval on the laptop.</summary>
    bool ConfirmEveryConnection { get; }
    /// <summary>A trusted device is accepted only from the address it paired from.</summary>
    bool BindToPairedAddress { get; }
    /// <summary>An idle connection ends after this long (the phone then reconnects with new keys).</summary>
    TimeSpan IdleTimeout { get; }
    /// <summary>Days a paired device stays trusted before it must pair again.</summary>
    double TrustDays { get; }
    /// <summary>When set, the server uses HTTPS with this certificate instead of plain HTTP.</summary>
    System.Security.Cryptography.X509Certificates.X509Certificate2? HttpsCertificate => null;
}
