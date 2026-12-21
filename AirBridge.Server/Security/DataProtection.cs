using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Server.Security;

/// <summary>Encrypts local state files (trusted devices, settings, certificate) at rest.</summary>
public interface IDataProtection
{
    byte[] Protect(byte[] data);
    /// <summary>Returns null if the data cannot be decrypted (other user, other machine, or corrupted).</summary>
    byte[]? Unprotect(byte[] data);
}

/// <summary>No protection (tests that inspect files).</summary>
public sealed class NoDataProtection : IDataProtection
{
    public byte[] Protect(byte[] data) => data;
    public byte[]? Unprotect(byte[] data) => data;
}

/// <summary>
/// Windows: DPAPI bound to the current Windows user. Other platforms: AES-256-GCM with a random
/// key kept in a file readable only by the current user (0600). The file holds no key material
/// for other users, and copying the protected files to another account or machine makes them unreadable.
/// </summary>
public sealed class PlatformDataProtection : IDataProtection
{
    static readonly byte[] Magic = "ABP1"u8.ToArray();
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AirBridge local data v1");
    readonly byte[]? _key;

    public PlatformDataProtection(string dataDir)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(dataDir);
        var keyFile = Path.Combine(dataDir, ".storage-key");
        if (File.Exists(keyFile) && File.ReadAllBytes(keyFile) is { Length: 32 } existing)
        {
            _key = existing;
            return;
        }
        _key = RandomNumberGenerator.GetBytes(32);
        using (var fs = new FileStream(keyFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            fs.Write(_key);
        }
    }

    public byte[] Protect(byte[] data)
    {
        if (OperatingSystem.IsWindows())
            return [.. Magic, .. ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser)];
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct = new byte[data.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(_key!, 16);
        gcm.Encrypt(nonce, data, ct, tag, Magic);
        return [.. Magic, .. nonce, .. tag, .. ct];
    }

    public byte[]? Unprotect(byte[] data)
    {
        if (data.Length < Magic.Length || !data.AsSpan(0, 4).SequenceEqual(Magic)) return null;
        try
        {
            if (OperatingSystem.IsWindows())
                return ProtectedData.Unprotect(data[4..], Entropy, DataProtectionScope.CurrentUser);
            if (data.Length < 4 + 12 + 16) return null;
            var nonce = data[4..16];
            var tag = data[16..32];
            var ct = data[32..];
            var pt = new byte[ct.Length];
            using var gcm = new AesGcm(_key!, 16);
            gcm.Decrypt(nonce, ct, tag, pt, Magic);
            return pt;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>True if the bytes look like a protected blob (vs. a legacy plain JSON file).</summary>
    public static bool IsProtected(byte[] data) => data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual(Magic);
}
