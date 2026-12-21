using System.Security.Cryptography;

namespace AirBridge.Server.Security;

public sealed record PairingOptions(TimeSpan CodeTtl, int MaxPending, int MaxAttempts)
{
    public static readonly PairingOptions Default = new(TimeSpan.FromSeconds(120), 4, 5);
}

public enum ConfirmFailure { NotFound, Expired, WrongCode, NotPending, Locked }

public sealed record ConfirmResult(PairingRequestInfo? Request, ConfirmFailure? Failure)
{
    public bool Ok => Failure is null;
}

/// <summary>Returned to the phone when it asks to pair: the laptop's key and its commitment (no code yet).</summary>
public sealed record PairingTicket(string Id, string Secret, long ExpiresAt, string Pk, string Commit);

public enum RevealFailure { NotFound, NotPending, AlreadyRevealed, BadRequest }

/// <summary>
/// Pairing with numeric comparison over an X25519 key exchange (protocol v2):
/// 1. the phone sends its public key; the laptop answers with its public key and a commitment
///    to a random value; 2. the phone reveals its random value, the laptop opens the commitment;
/// 3. both derive the same six-digit code from the shared secret, both keys and both random
///    values, and the user confirms on BOTH devices that the codes match. A man-in-the-middle
///    produces different codes on the two screens. Then both sides derive the same device
///    credential; nothing secret is ever sent in the clear.
/// </summary>
public sealed class PairingManager : IDisposable
{
    sealed class Request
    {
        public required string Id;
        public required string Secret;
        public string? Code;
        public required byte[] PkPhone;
        public required byte[] PkLaptop;
        public required byte[] PrivLaptop;
        public required byte[] NLaptop;
        public byte[]? NPhone;
        public byte[]? Shared;
        public bool Restart;
        public required string DeviceName;
        public required string Platform;
        public required string Ip;
        public long CreatedAt;
        public long ExpiresAt;
        public bool DesktopConfirmed;
        public bool DeviceConfirmed;
        public PairingStatus Status = PairingStatus.Pending;
        public int Attempts;
        public string? DeviceId;
        public bool DeviceTaken;
        public long RemoveAt = long.MaxValue;
    }

    readonly Dictionary<string, Request> _requests = new();
    readonly Lock _gate = new();
    readonly Timer _sweeper;
    readonly PairingOptions _opts;

    public event Action? Changed;
    /// <summary>Raised when both sides confirmed, with the derived device credential; the handler must call <see cref="AttachDevice"/>.</summary>
    public event Action<PairingRequestInfo, byte[]>? Paired;

    public PairingManager(PairingOptions? opts = null)
    {
        _opts = opts ?? PairingOptions.Default;
        _sweeper = new Timer(_ => Sweep(), null, 1000, 1000);
    }

    public PairingTicket? Create(string deviceName, string platform, string ip, byte[] pkPhone)
    {
        if (pkPhone.Length != 32) return null;
        PairingTicket ticket;
        lock (_gate)
        {
            SweepLocked();
            // One pending request per IP: asking again replaces the old one.
            foreach (var r in _requests.Values.Where(r => r.Status == PairingStatus.Pending && r.Ip == ip).ToList())
                FinishLocked(r, PairingStatus.Cancelled);
            if (_requests.Values.Count(r => r.Status == PairingStatus.Pending) >= _opts.MaxPending) return null;
            var now = Clock.Now();
            var (priv, pub) = E2E.NewKeyPair();
            var req = new Request
            {
                Id = Crypto.RandomId(), Secret = Crypto.RandomToken(24),
                PkPhone = pkPhone, PkLaptop = pub, PrivLaptop = priv, NLaptop = E2E.RandomBytes(32),
                DeviceName = deviceName, Platform = platform, Ip = ip,
                CreatedAt = now, ExpiresAt = now + (long)_opts.CodeTtl.TotalMilliseconds,
            };
            _requests[req.Id] = req;
            ticket = new PairingTicket(req.Id, req.Secret, req.ExpiresAt, E2E.B64(pub), E2E.B64(E2E.PairCommit(pub, pkPhone, req.NLaptop)));
        }
        Changed?.Invoke();
        return ticket;
    }

    /// <summary>
    /// Ends the current attempt so the phone starts a fresh key exchange (a new code needs new
    /// keys and random values). The phone restarts automatically.
    /// </summary>
    public bool Regenerate(string id)
    {
        lock (_gate)
        {
            if (!_requests.TryGetValue(id, out var r) || r.Status != PairingStatus.Pending) return false;
            r.Restart = true;
            FinishLocked(r, PairingStatus.Expired);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Step 2: the phone reveals its random value; returns the laptop's (opening the commitment).</summary>
    public (string? NLaptop, RevealFailure? Failure) Reveal(string id, string? secret, byte[]? nPhone)
    {
        if (nPhone is not { Length: 32 }) return (null, RevealFailure.BadRequest);
        string n;
        lock (_gate)
        {
            if (!_requests.TryGetValue(id, out var r) || !Crypto.SafeEquals(r.Secret, secret)) return (null, RevealFailure.NotFound);
            if (r.Status != PairingStatus.Pending || r.ExpiresAt <= Clock.Now()) return (null, RevealFailure.NotPending);
            if (r.NPhone is not null) return (null, RevealFailure.AlreadyRevealed);
            try { r.Shared = E2E.Agree(r.PrivLaptop, r.PkPhone); }
            catch (CryptographicException) { FinishLocked(r, PairingStatus.Rejected); return (null, RevealFailure.BadRequest); }
            r.NPhone = nPhone;
            r.Code = E2E.PairCode(r.Shared, r.PkPhone, r.PkLaptop, nPhone, r.NLaptop);
            n = E2E.B64(r.NLaptop);
        }
        Changed?.Invoke();
        return (n, null);
    }

    public bool VerifySecret(string id, string? secret)
    {
        lock (_gate) return _requests.TryGetValue(id, out var r) && Crypto.SafeEquals(r.Secret, secret);
    }

    public ConfirmResult ConfirmDesktop(string id, string code) => Confirm(id, code, desktop: true);

    public ConfirmResult ConfirmDevice(string id, string? secret, string code) =>
        VerifySecret(id, secret) ? Confirm(id, code, desktop: false) : new(null, ConfirmFailure.NotFound);

    ConfirmResult Confirm(string id, string code, bool desktop)
    {
        ConfirmResult result;
        PairingRequestInfo? paired = null;
        byte[]? credential = null;
        lock (_gate)
        {
            SweepLocked();
            if (!_requests.TryGetValue(id, out var r)) return new(null, ConfirmFailure.NotFound);
            if (r.Status == PairingStatus.Expired || r.ExpiresAt <= Clock.Now())
            {
                FinishLocked(r, PairingStatus.Expired);
                result = new(null, ConfirmFailure.Expired);
            }
            else if (r.Status != PairingStatus.Pending || r.Code is null || r.Shared is null || r.NPhone is null)
            {
                return new(null, ConfirmFailure.NotPending);
            }
            else if (!Crypto.SafeEquals(r.Code, code ?? ""))
            {
                r.Attempts++;
                if (r.Attempts >= _opts.MaxAttempts)
                {
                    FinishLocked(r, PairingStatus.Rejected);
                    result = new(null, ConfirmFailure.Locked);
                }
                else result = new(null, ConfirmFailure.WrongCode);
            }
            else
            {
                if (desktop) r.DesktopConfirmed = true; else r.DeviceConfirmed = true;
                if (r.DesktopConfirmed && r.DeviceConfirmed)
                {
                    r.Status = PairingStatus.Paired;
                    paired = ToInfo(r);
                    credential = E2E.DeviceCredential(r.Shared, r.PkPhone, r.PkLaptop, r.NPhone, r.NLaptop);
                    WipeLocked(r);
                }
                result = new(ToInfo(r), null);
            }
        }
        if (paired is not null && credential is not null)
        {
            Paired?.Invoke(paired, credential);
            CryptographicOperations.ZeroMemory(credential);
        }
        Changed?.Invoke();
        return result;
    }

    public void AttachDevice(string id, string deviceId)
    {
        lock (_gate) if (_requests.TryGetValue(id, out var r)) r.DeviceId = deviceId;
        Changed?.Invoke();
    }

    /// <summary>The new device id, handed to the phone once (the credential itself is never sent).</summary>
    public string? TakeDevice(string id)
    {
        lock (_gate)
        {
            if (!_requests.TryGetValue(id, out var r) || r.Status != PairingStatus.Paired || r.DeviceId is null || r.DeviceTaken) return null;
            r.DeviceTaken = true;
            r.RemoveAt = Clock.Now() + 30_000;
            return r.DeviceId;
        }
    }

    public bool Reject(string id) => Finish(id, PairingStatus.Rejected);
    public bool Cancel(string id) => Finish(id, PairingStatus.Cancelled);

    bool Finish(string id, PairingStatus status)
    {
        lock (_gate)
        {
            if (!_requests.TryGetValue(id, out var r) || r.Status != PairingStatus.Pending) return false;
            FinishLocked(r, status);
        }
        Changed?.Invoke();
        return true;
    }

    public PairingRequestInfo? Get(string id)
    {
        lock (_gate) return _requests.TryGetValue(id, out var r) ? ToInfo(r) : null;
    }

    /// <summary>Pending requests the desktop should display (the code appears once the phone revealed its value).</summary>
    public IReadOnlyList<PairingRequestInfo> List()
    {
        lock (_gate) return _requests.Values.Where(r => r.Status == PairingStatus.Pending).Select(ToInfo).ToList();
    }

    public void ClearAll()
    {
        lock (_gate) _requests.Clear();
        Changed?.Invoke();
    }

    void FinishLocked(Request r, PairingStatus status)
    {
        r.Status = status;
        r.RemoveAt = Clock.Now() + 60_000;
        WipeLocked(r);
    }

    static void WipeLocked(Request r)
    {
        CryptographicOperations.ZeroMemory(r.PrivLaptop);
        if (r.Shared is not null) CryptographicOperations.ZeroMemory(r.Shared);
    }

    void Sweep()
    {
        bool changed;
        lock (_gate) changed = SweepLocked();
        if (changed) Changed?.Invoke();
    }

    bool SweepLocked()
    {
        var now = Clock.Now();
        var changed = false;
        foreach (var r in _requests.Values.ToList())
        {
            if (r.Status == PairingStatus.Pending && r.ExpiresAt <= now) { FinishLocked(r, PairingStatus.Expired); changed = true; }
            if (r.RemoveAt <= now) _requests.Remove(r.Id);
        }
        return changed;
    }

    static PairingRequestInfo ToInfo(Request r) =>
        new(r.Id, r.Code, r.DeviceName, r.Platform, r.Ip, r.CreatedAt, r.ExpiresAt, r.DesktopConfirmed, r.DeviceConfirmed, r.Status, r.Restart);

    public void Dispose() => _sweeper.Dispose();
}
