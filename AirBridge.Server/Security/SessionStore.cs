using System.Security.Cryptography;
using System.Text.Json;

namespace AirBridge.Server.Security;

/// <summary>A trusted (paired) device.</summary>
public sealed class SessionRecord
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Platform { get; init; }
    /// <summary>Device credential (base64url), derived during pairing; never sent over the network.</summary>
    public required string Credential { get; init; }
    /// <summary>When the device was first paired.</summary>
    public long PairedAt { get; init; }
    public long LastSeen { get; set; }
    /// <summary>Trust ends at this time; the device must pair again.</summary>
    public long ExpiresAt { get; set; }
    /// <summary>Address the device paired from.</summary>
    public string PairedIp { get; set; } = "";
    public string LastIp { get; set; } = "";
    /// <summary>Quick Save may auto-accept files from this device.</summary>
    public bool QuickSaveAllowed { get; set; } = true;
}

/// <summary>
/// Trusted devices. The list is stored encrypted at rest (<see cref="IDataProtection"/>: DPAPI on
/// Windows). Credentials are never logged and never leave this process except to that file.
/// </summary>
public sealed class SessionStore
{
    readonly Dictionary<string, SessionRecord> _sessions = new();
    readonly Lock _gate = new();
    readonly string? _file;
    readonly Func<double> _trustDays;
    readonly IDataProtection _protection;
    Timer? _saveTimer;

    public event Action? Changed;
    public event Action<string>? Revoked;

    public SessionStore(string? file, Func<double> trustDays, IDataProtection? protection = null)
    {
        _file = file;
        _trustDays = trustDays;
        _protection = protection ?? new NoDataProtection();
        Load();
    }

    public SessionRecord Create(string name, string platform, string ip, byte[] credential)
    {
        var now = Clock.Now();
        var rec = new SessionRecord
        {
            Id = Guid.NewGuid().ToString(), Name = name, Platform = platform, Credential = E2E.B64(credential),
            PairedAt = now, LastSeen = now, ExpiresAt = now + (long)(_trustDays() * 86_400_000), PairedIp = ip, LastIp = ip,
        };
        lock (_gate) _sessions[rec.Id] = rec;
        OnChanged();
        return rec;
    }

    public SessionRecord? Get(string id)
    {
        lock (_gate) return _sessions.GetValueOrDefault(id);
    }

    /// <summary>A copy of the device credential (callers wipe it after use).</summary>
    public byte[]? Credential(string id)
    {
        lock (_gate) return _sessions.TryGetValue(id, out var s) ? E2E.FromB64(s.Credential, 32) : null;
    }

    public void Touch(string id, string? ip = null)
    {
        lock (_gate)
            if (_sessions.TryGetValue(id, out var s))
            {
                s.LastSeen = Clock.Now();
                if (ip is not null) s.LastIp = ip;
            }
        ScheduleSave();
    }

    public void SetQuickSaveAllowed(string id, bool allowed)
    {
        lock (_gate) if (_sessions.TryGetValue(id, out var s)) s.QuickSaveAllowed = allowed;
        OnChanged();
    }

    /// <summary>Forgets a device: it loses access immediately and must pair again.</summary>
    public bool Revoke(string id)
    {
        bool ok;
        lock (_gate) ok = _sessions.Remove(id);
        if (!ok) return false;
        OnChanged();
        Revoked?.Invoke(id);
        return true;
    }

    public void RevokeAll()
    {
        foreach (var s in List()) Revoke(s.Id);
    }

    public IReadOnlyList<SessionRecord> List()
    {
        Prune();
        lock (_gate) return _sessions.Values.OrderByDescending(s => s.LastSeen).ToList();
    }

    public void Prune()
    {
        var now = Clock.Now();
        List<string> dead;
        lock (_gate) dead = _sessions.Values.Where(s => s.ExpiresAt <= now).Select(s => s.Id).ToList();
        foreach (var id in dead) Revoke(id);
    }

    public void Flush()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;
        Save();
    }

    void OnChanged()
    {
        Changed?.Invoke();
        ScheduleSave();
    }

    void ScheduleSave()
    {
        if (_file is null) return;
        lock (_gate)
        {
            if (_saveTimer is not null) return;
            _saveTimer = new Timer(_ =>
            {
                lock (_gate) { _saveTimer?.Dispose(); _saveTimer = null; }
                Save();
            }, null, 1500, Timeout.Infinite);
        }
    }

    void Save()
    {
        if (_file is null) return;
        try
        {
            byte[] json;
            lock (_gate) json = JsonSerializer.SerializeToUtf8Bytes(_sessions.Values.ToList(), Json.Options);
            var data = _protection.Protect(json);
            CryptographicOperations.ZeroMemory(json);
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, _file, overwrite: true);
        }
        catch { /* best effort – trusted devices keep working in memory */ }
    }

    void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        try
        {
            var raw = File.ReadAllBytes(_file);
            var json = _protection.Unprotect(raw);
            if (json is null) return; // another user's / machine's file, or a pre-2.1 format: start fresh
            var list = JsonSerializer.Deserialize<List<SessionRecord>>(json, Json.Options) ?? [];
            foreach (var s in list.Where(s => E2E.FromB64(s.Credential, 32) is not null)) _sessions[s.Id] = s;
        }
        catch { /* corrupt or old-format file: start fresh (devices pair again) */ }
    }
}
