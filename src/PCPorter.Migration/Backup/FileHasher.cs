using System.Buffers;
using System.IO.Hashing;

namespace PCPorter.Migration.Backup;

/// <summary>
/// The backup's content hash: 64-bit xxHash3 (seed 0) as 16 lowercase hex digits, as stored in backup.db. It finds copy
/// and drive errors (verify, top-up); it is not a security hash (quarantine rows use SHA-256). Streams are read in
/// pieces of <see cref="BufferSize"/>, never loaded whole.
/// </summary>
public static class FileHasher
{
    public const int BufferSize = 1 << 20;

    public static string Hash(Stream source, CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try { return CopyAndHash(source, null, buffer, ct).Hash; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static string HashFile(string path, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        return Hash(fs, ct);
    }

    /// <summary>Copies <paramref name="from"/> to <paramref name="to"/> (none: hash only) and hashes the bytes in the same pass.</summary>
    public static (string Hash, long Length) CopyAndHash(Stream from, Stream? to, byte[] buffer, CancellationToken ct)
    {
        var h = new XxHash3();
        long length = 0;
        int n;
        while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            h.Append(buffer.AsSpan(0, n));
            to?.Write(buffer, 0, n);
            length += n;
        }
        ct.ThrowIfCancellationRequested();
        return (ToHex(h.GetCurrentHashAsUInt64()), length);
    }

    public static string ToHex(ulong hash) => hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
}
