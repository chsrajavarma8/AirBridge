using System.Buffers;
using System.Security.Cryptography;

namespace AirBridge.Server.Transfers;

/// <summary>Streaming SHA-256 – files are never loaded into memory as a whole.</summary>
public static class Integrity
{
    public static async Task<string> Sha256FileAsync(string path, int bufferSize, CancellationToken ct, Action<long>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var info = new FileInfo(path);
        await HashRangeAsync(path, 0, info.Length, hash, bufferSize, ct, progress);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Feeds bytes [start, end) of a file into <paramref name="hash"/>.</summary>
    public static async Task HashRangeAsync(string path, long start, long end, IncrementalHash hash, int bufferSize,
        CancellationToken ct, Action<long>? progress = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            fs.Position = start;
            var left = end - start;
            long done = 0;
            while (left > 0)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(bufferSize, left)), ct);
                if (n == 0) throw new EndOfStreamException("File shrank while hashing");
                hash.AppendData(buffer, 0, n);
                left -= n;
                done += n;
                progress?.Invoke(done);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
