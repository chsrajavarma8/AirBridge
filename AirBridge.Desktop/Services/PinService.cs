using AirBridge.Server.Security;

namespace AirBridge.Desktop.Services;

/// <summary>
/// Optional app PIN (PBKDF2-hashed, never stored in clear) guarding Settings and sensitive actions
/// (stopping the server, disconnecting devices). After a correct PIN the app stays unlocked
/// for a few minutes or until the window is hidden.
/// </summary>
public sealed class PinService(SettingsService settings)
{
    static readonly TimeSpan UnlockWindow = TimeSpan.FromMinutes(5);
    readonly PinProtector _protector = new();
    DateTime _unlockedUntil = DateTime.MinValue;

    public bool Enabled => !string.IsNullOrEmpty(settings.Value.PinHash);
    public bool IsUnlocked => !Enabled || DateTime.UtcNow < _unlockedUntil;
    public TimeSpan LockoutRemaining => _protector.LockoutRemaining;

    public bool TryUnlock(string pin)
    {
        if (!Enabled) return true;
        if (!_protector.Check(pin, settings.Value.PinHash!)) return false;
        _unlockedUntil = DateTime.UtcNow + UnlockWindow;
        return true;
    }

    public void Touch()
    {
        if (Enabled && IsUnlocked) _unlockedUntil = DateTime.UtcNow + UnlockWindow;
    }

    public void Lock() => _unlockedUntil = DateTime.MinValue;

    public void SetPin(string pin)
    {
        if (!PinProtector.IsValidPin(pin)) throw new ArgumentException("PIN must be 4–8 digits");
        settings.Update(s => s.PinHash = PinProtector.Hash(pin));
        _unlockedUntil = DateTime.UtcNow + UnlockWindow;
    }

    public void RemovePin() => settings.Update(s => s.PinHash = null);
}
