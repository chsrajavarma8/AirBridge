using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using BcChaCha = Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305;

namespace AirBridge.Server.Security;

/// <summary>
/// Cryptographic building blocks of the AirBridge protocol (version 2). Only standard,
/// well-reviewed primitives are used: X25519 (RFC 7748), HKDF-SHA-256 (RFC 5869),
/// HMAC-SHA-256, SHA-256 and ChaCha20-Poly1305 (RFC 8439). The phone implements the same
/// constructions (AirBridge.Mobile/src/services/e2e.ts); both sides are checked against
/// shared test vectors.
/// </summary>
public static class E2E
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    /// <summary>Plaintext bytes per encrypted file chunk.</summary>
    public const int ChunkSize = 1 << 20;
    /// <summary>Largest accepted frame (one chunk plus its tag).</summary>
    public const int MaxFrame = ChunkSize + TagSize;

    static readonly SecureRandom Random = new();

    // ------------------------------------------------------------------ encoding

    public static string B64(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Decodes base64url; returns null for malformed input or a wrong length.</summary>
    public static byte[]? FromB64(string? s, int? expectedLength = null)
    {
        if (s is null || s.Length > 512 * 1024) return null;
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try
        {
            var b = Convert.FromBase64String(t);
            return expectedLength is { } n && b.Length != n ? null : b;
        }
        catch (FormatException) { return null; }
    }

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    public static byte[] Concat(params byte[][] parts)
    {
        var r = new byte[parts.Sum(p => p.Length)];
        var o = 0;
        foreach (var p in parts) { p.CopyTo(r, o); o += p.Length; }
        return r;
    }

    public static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    // ------------------------------------------------------------------ primitives

    public static (byte[] Private, byte[] Public) NewKeyPair()
    {
        var priv = new X25519PrivateKeyParameters(Random);
        return (priv.GetEncoded(), priv.GeneratePublicKey().GetEncoded());
    }

    /// <summary>X25519 shared secret. Throws for malformed or low-order public keys.</summary>
    public static byte[] Agree(byte[] privateKey, byte[] peerPublic)
    {
        if (privateKey.Length != 32 || peerPublic.Length != 32) throw new CryptographicException("Bad key length");
        var a = new X25519Agreement();
        a.Init(new X25519PrivateKeyParameters(privateKey));
        var secret = new byte[32];
        // BouncyCastle rejects low-order points itself (InvalidOperationException); normalise so
        // callers handle every bad key the same way.
        try { a.CalculateAgreement(new X25519PublicKeyParameters(peerPublic), secret, 0); }
        catch (InvalidOperationException) { throw new CryptographicException("Invalid public key"); }
        if (secret.All(b => b == 0)) throw new CryptographicException("Invalid public key");
        return secret;
    }

    public static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt, info);

    public static byte[] Hmac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    public static byte[] Sha256(byte[] data) => SHA256.HashData(data);

    public static bool FixedEquals(byte[]? a, byte[]? b) =>
        a is not null && b is not null && a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>ChaCha20-Poly1305: returns ciphertext || 16-byte tag.</summary>
    public static byte[] Seal(byte[] key, byte[] nonce, ReadOnlySpan<byte> plaintext, byte[] ad)
    {
        var output = new byte[plaintext.Length + TagSize];
        if (ChaCha20Poly1305.IsSupported)
        {
            using var c = new ChaCha20Poly1305(key);
            c.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), ad);
            return output;
        }
        var bc = new BcChaCha();
        bc.Init(true, new AeadParameters(new KeyParameter(key), 128, nonce, ad));
        var n = bc.ProcessBytes(plaintext, output);
        bc.DoFinal(output.AsSpan(n));
        return output;
    }

    /// <summary>Decrypts and authenticates; returns false (and writes nothing usable) if the data was altered.</summary>
    public static bool TryOpen(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealedData, byte[] ad, Span<byte> plaintext)
    {
        if (sealedData.Length < TagSize || plaintext.Length != sealedData.Length - TagSize) return false;
        var ct = sealedData[..^TagSize];
        var tag = sealedData[^TagSize..];
        if (ChaCha20Poly1305.IsSupported)
        {
            using var c = new ChaCha20Poly1305(key);
            try { c.Decrypt(nonce, ct, tag, plaintext, ad); return true; }
            catch (AuthenticationTagMismatchException) { plaintext.Clear(); return false; }
        }
        var bc = new BcChaCha();
        bc.Init(false, new AeadParameters(new KeyParameter(key), 128, nonce, ad));
        try
        {
            var buf = new byte[plaintext.Length];
            var n = bc.ProcessBytes(sealedData, buf);
            bc.DoFinal(buf.AsSpan(n));
            buf.CopyTo(plaintext);
            return true;
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException) { plaintext.Clear(); return false; }
    }

    public static byte[]? Open(byte[] key, byte[] nonce, byte[] sealedData, byte[] ad)
    {
        if (sealedData.Length < TagSize) return null;
        var p = new byte[sealedData.Length - TagSize];
        return TryOpen(key, nonce, sealedData, ad, p) ? p : null;
    }

    // ------------------------------------------------------------------ pairing

    /// <summary>Commitment to the laptop's pairing key and random value, sent before the phone reveals its own.</summary>
    public static byte[] PairCommit(byte[] pkLaptop, byte[] pkPhone, byte[] nLaptop) =>
        Sha256(Concat(Utf8("AB-commit-v2"), pkLaptop, pkPhone, nLaptop));

    /// <summary>
    /// Six-digit comparison code (numeric comparison). It depends on the shared secret, both
    /// public keys and both random values; a man-in-the-middle ends up with different codes on
    /// the two screens (the commitment stops it from choosing values that collide).
    /// </summary>
    public static string PairCode(byte[] shared, byte[] pkPhone, byte[] pkLaptop, byte[] nPhone, byte[] nLaptop)
    {
        var mac = Hmac(shared, Concat(Utf8("AB-code-v2"), pkPhone, pkLaptop, nPhone, nLaptop));
        return (BinaryPrimitives.ReadUInt64BigEndian(mac) % 1_000_000UL).ToString("D6");
    }

    /// <summary>Long-term device credential derived on both sides; it never crosses the network.</summary>
    public static byte[] DeviceCredential(byte[] shared, byte[] pkPhone, byte[] pkLaptop, byte[] nPhone, byte[] nLaptop) =>
        Hkdf(shared, Sha256(Concat(Utf8("AB-pair-v2"), pkPhone, pkLaptop, nPhone, nLaptop)), Utf8("AB-device-credential-v2"), 32);

    // ------------------------------------------------------------------ connection handshake

    public static byte[] OpenMac(byte[] credential, string deviceId, byte[] ePkPhone, byte[] nPhone) =>
        Hmac(credential, Concat(Utf8("AB-open-v2|" + deviceId + "|"), ePkPhone, nPhone));

    public static byte[] Transcript(string deviceId, byte[] ePkPhone, byte[] nPhone, byte[] ePkLaptop, byte[] nLaptop) =>
        Sha256(Concat(Utf8("AB-open-v2|" + deviceId + "|"), ePkPhone, nPhone, ePkLaptop, nLaptop));

    public static byte[] OpenOkMac(byte[] credential, byte[] transcript, string sid) =>
        Hmac(credential, Concat(Utf8("AB-open-ok-v2"), transcript, Utf8(sid)));

    /// <summary>Per-connection keys: request authentication, phone→laptop and laptop→phone encryption.</summary>
    public static (byte[] Auth, byte[] PhoneToLaptop, byte[] LaptopToPhone) SessionKeys(byte[] shared, byte[] credential, byte[] transcript)
    {
        var okm = Hkdf(shared, credential, Concat(Utf8("AB-keys-v2"), transcript), 96);
        return (okm[..32], okm[32..64], okm[64..]);
    }

    public static string RequestSignature(byte[] authKey, string method, string pathAndQuery, string nonce, string bodyHash) =>
        B64(Hmac(authKey, Utf8($"AB-req-v2\n{method.ToUpperInvariant()}\n{pathAndQuery}\n{nonce}\n{bodyHash}")));

    public static byte[] RpcAd(bool request, string sid, string requestNonce) =>
        Utf8($"AB-rpc-v2|{(request ? "req" : "res")}|{sid}|{requestNonce}");

    public static byte[] WsAd(bool toPhone, string sid, long counter) =>
        Utf8($"AB-ws-v2|{(toPhone ? "l2p" : "p2l")}|{sid}|{counter}");

    // ------------------------------------------------------------------ file chunks

    public static byte[] FileKey(byte[] directionKey, byte[] fileSalt, string transferId) =>
        Hkdf(directionKey, fileSalt, Utf8("AB-file-v2|" + transferId), 32);

    public static long ChunkCount(long size) => Math.Max(1, (size + ChunkSize - 1) / ChunkSize);

    public static byte[] ChunkNonce(long index)
    {
        var n = new byte[NonceSize];
        BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), index);
        return n;
    }

    /// <summary>Binds each chunk to its transfer, position and "last chunk" flag, so chunks cannot be reordered, dropped or truncated.</summary>
    public static byte[] ChunkAd(string transferId, long index, long total) =>
        Utf8($"AB-chunk-v2|{transferId}|{index}|{total}|{(index == total - 1 ? 1 : 0)}");
}
