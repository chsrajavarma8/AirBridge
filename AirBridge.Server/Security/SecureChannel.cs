using System.Security.Cryptography;

namespace AirBridge.Server.Security;

/// <summary>
/// One authenticated, encrypted connection from a paired phone (one page load). Its keys come
/// from a fresh X25519 exchange authenticated with the device credential, live only in memory
/// and are wiped when the connection ends.
/// </summary>
public sealed class SecureSession
{
    const int NonceMemory = 20_000;

    public required string Sid { get; init; }
    public required string DeviceId { get; init; }
    public required string Ip { get; init; }
    public required byte[] AuthKey { get; init; }
    public required byte[] PhoneToLaptop { get; init; }
    public required byte[] LaptopToPhone { get; init; }
    public long CreatedAt { get; init; }
    public long LastUsed { get; set; }
    /// <summary>False while the laptop user has not yet allowed this connection ("confirm every connection").</summary>
    public bool Approved { get; set; } = true;
    /// <summary>The phone's "Encrypt" switch (files the laptop sends are encrypted if this or the laptop setting is on).</summary>
    public bool PrefersEncryption { get; set; } = true;
    public bool Closed { get; private set; }

    readonly HashSet<string> _seen = [];
    readonly Queue<string> _order = new();
    readonly Lock _gate = new();
    long _wsOut, _wsIn;

    /// <summary>Records a request nonce; false if it was already used (replay).</summary>
    public bool RememberNonce(string nonce)
    {
        lock (_gate)
        {
            if (!_seen.Add(nonce)) return false;
            _order.Enqueue(nonce);
            if (_order.Count > NonceMemory) _seen.Remove(_order.Dequeue());
            return true;
        }
    }

    public long NextOutgoingCounter() => Interlocked.Increment(ref _wsOut);

    /// <summary>Incoming WebSocket messages must arrive in strictly increasing order.</summary>
    public bool AcceptIncomingCounter(long counter)
    {
        lock (_gate)
        {
            if (counter <= _wsIn) return false;
            _wsIn = counter;
            return true;
        }
    }

    internal void Destroy()
    {
        Closed = true;
        CryptographicOperations.ZeroMemory(AuthKey);
        CryptographicOperations.ZeroMemory(PhoneToLaptop);
        CryptographicOperations.ZeroMemory(LaptopToPhone);
    }
}

public sealed record OpenReply(string Sid, string Pk, string Nonce, string Mac, bool Approved);

public enum OpenFailure { UnknownDevice, BadRequest, BadMac, Expired, IpChanged }

/// <summary>Creates, looks up and ends <see cref="SecureSession"/>s.</summary>
public sealed class ChannelManager : IDisposable
{
    readonly Dictionary<string, SecureSession> _sessions = new();
    readonly Lock _gate = new();
    readonly SessionStore _devices;
    readonly Func<TimeSpan> _idle;
    readonly Func<bool> _confirmEveryConnection;
    readonly Func<bool> _bindToPairedAddress;
    readonly Timer _sweeper;

    /// <summary>Raised when a connection waits for the laptop user's approval, or one ended.</summary>
    public event Action? Changed;
    public event Action<SecureSession>? Closed;

    public ChannelManager(SessionStore devices, Func<TimeSpan> idleTimeout, Func<bool> confirmEveryConnection, Func<bool> bindToPairedAddress)
    {
        _devices = devices;
        _idle = idleTimeout;
        _confirmEveryConnection = confirmEveryConnection;
        _bindToPairedAddress = bindToPairedAddress;
        _sweeper = new Timer(_ => Sweep(), null, 30_000, 30_000);
    }

    public (OpenReply? Reply, OpenFailure? Failure) Open(string deviceId, string ip, string? pkB64, string? nonceB64, string? macB64)
    {
        var ePkPhone = E2E.FromB64(pkB64, 32);
        var nPhone = E2E.FromB64(nonceB64, 16);
        var mac = E2E.FromB64(macB64, 32);
        if (ePkPhone is null || nPhone is null || mac is null || deviceId.Length > 64) return (null, OpenFailure.BadRequest);
        var device = _devices.Get(deviceId);
        var credential = device is null ? null : _devices.Credential(deviceId);
        if (device is null || credential is null) return (null, OpenFailure.UnknownDevice);
        if (!E2E.FixedEquals(E2E.OpenMac(credential, deviceId, ePkPhone, nPhone), mac)) return (null, OpenFailure.BadMac);
        if (device.ExpiresAt <= Clock.Now()) { _devices.Revoke(deviceId); return (null, OpenFailure.Expired); }
        if (_bindToPairedAddress() && !string.IsNullOrEmpty(device.PairedIp) && device.PairedIp != ip) return (null, OpenFailure.IpChanged);

        var (priv, pub) = E2E.NewKeyPair();
        byte[] shared;
        try { shared = E2E.Agree(priv, ePkPhone); }
        catch (CryptographicException) { return (null, OpenFailure.BadRequest); }
        finally { CryptographicOperations.ZeroMemory(priv); }
        var nLaptop = E2E.RandomBytes(16);
        var transcript = E2E.Transcript(deviceId, ePkPhone, nPhone, pub, nLaptop);
        var (auth, p2l, l2p) = E2E.SessionKeys(shared, credential, transcript);
        CryptographicOperations.ZeroMemory(shared);
        var now = Clock.Now();
        var s = new SecureSession
        {
            Sid = E2E.B64(E2E.RandomBytes(16)), DeviceId = deviceId, Ip = ip, AuthKey = auth, PhoneToLaptop = p2l, LaptopToPhone = l2p,
            CreatedAt = now, LastUsed = now, Approved = !_confirmEveryConnection(),
        };
        var reply = new OpenReply(s.Sid, E2E.B64(pub), E2E.B64(nLaptop), E2E.B64(E2E.OpenOkMac(credential, transcript, s.Sid)), s.Approved);
        CryptographicOperations.ZeroMemory(credential);
        lock (_gate) _sessions[s.Sid] = s;
        _devices.Touch(deviceId, ip);
        Changed?.Invoke();
        return (reply, null);
    }

    public SecureSession? Get(string? sid)
    {
        if (string.IsNullOrEmpty(sid) || sid.Length > 64) return null;
        lock (_gate) return _sessions.GetValueOrDefault(sid);
    }

    public IReadOnlyList<SecureSession> ForDevice(string deviceId)
    {
        lock (_gate) return _sessions.Values.Where(s => s.DeviceId == deviceId && !s.Closed).ToList();
    }

    public IReadOnlyList<SecureSession> AwaitingApproval()
    {
        lock (_gate) return _sessions.Values.Where(s => !s.Approved && !s.Closed).ToList();
    }

    public bool Approve(string sid)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sid, out var s)) return false;
            s.Approved = true;
        }
        Changed?.Invoke();
        return true;
    }

    public void Deny(string sid) => Close(sid);

    public void Close(string sid)
    {
        SecureSession? s;
        lock (_gate) if (_sessions.Remove(sid, out s)) s.Destroy();
        if (s is not null) { Closed?.Invoke(s); Changed?.Invoke(); }
    }

    public void CloseDevice(string deviceId)
    {
        List<SecureSession> list;
        lock (_gate) list = _sessions.Values.Where(s => s.DeviceId == deviceId).ToList();
        foreach (var s in list) Close(s.Sid);
    }

    /// <summary>Ends every connection and wipes every key (Stop Sharing / server stop).</summary>
    public void CloseAll()
    {
        List<string> sids;
        lock (_gate) sids = _sessions.Keys.ToList();
        foreach (var sid in sids) Close(sid);
    }

    public void SweepNow() => Sweep();

    void Sweep()
    {
        var cutoff = Clock.Now() - (long)_idle().TotalMilliseconds;
        List<string> idle;
        lock (_gate) idle = _sessions.Values.Where(s => s.LastUsed < cutoff).Select(s => s.Sid).ToList();
        foreach (var sid in idle) Close(sid);
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        CloseAll();
    }
}
