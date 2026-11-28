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
    /// <param name="sparse"><paramref name="to"/> is a sparse file: pieces that are all zeros are skipped, not written.</param>
    /// <param name="accept">Sees the first piece read; false stops the copy with <see cref="RejectedException"/> (quarantine).</param>
    public static (string Hash, long Length) CopyAndHash(Stream from, Stream? to, byte[] buffer, CancellationToken ct, bool sparse = false,
        Func<ReadOnlySpan<byte>, bool>? accept = null)
    {
        var h = new XxHash3();
        long length = 0;
        int n;
        while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (length == 0 && accept is not null && !accept(buffer.AsSpan(0, n))) throw new RejectedException();
            h.Append(buffer.AsSpan(0, n));
            if (to is not null)
            {
                if (sparse && !buffer.AsSpan(0, n).ContainsAnyExcept((byte)0)) to.Seek(n, SeekOrigin.Current);
                else to.Write(buffer, 0, n);
            }
            length += n;
        }
        ct.ThrowIfCancellationRequested();
        if (sparse && to is not null) to.SetLength(length);       // a file that ends in zeros
        return (ToHex(h.GetCurrentHashAsUInt64()), length);
    }

    /// <summary>The first bytes were refused (<c>accept</c> returned false); nothing more was read.</summary>
    public sealed class RejectedException() : Exception("The file was refused after its first bytes.");

    public static string ToHex(ulong hash) => hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
}
