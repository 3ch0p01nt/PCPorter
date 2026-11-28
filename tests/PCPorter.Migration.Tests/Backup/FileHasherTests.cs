using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Tests.Backup;

public class FileHasherTests
{
    /// <summary>xxHash's own sanity buffer (xsum_sanity_check.c): byte i is the top byte of PRIME32 * PRIME64^i.</summary>
    static byte[] SanityBuffer(int length)
    {
        var buffer = new byte[length];
        ulong gen = 2654435761UL;
        for (int i = 0; i < length; i++) { buffer[i] = (byte)(gen >> 56); gen *= 11400714785074694797UL; }
        return buffer;
    }

    [Theory]
    [InlineData(0, "2d06800538d394c2")]       // the empty input
    [InlineData(1, "c44bdff4074eecdb")]       // 1-3 bytes
    [InlineData(6, "27b56a84cd2d7325")]       // 4-8 bytes
    [InlineData(12, "a713daf0dfbb77e7")]      // 9-16 bytes
    [InlineData(24, "a3fe70bf9d3510eb")]      // 17-128 bytes
    [InlineData(195, "cd94217ee362ec3a")]     // 129-240 bytes
    [InlineData(2048, "dd59e2c3a5f038e0")]    // more than one stripe block
    public void Matches_the_xxh3_64_reference_vectors(int length, string expected)
    {
        Assert.Equal(expected, FileHasher.Hash(new MemoryStream(SanityBuffer(length))));
    }

    [Fact]
    public void Same_bytes_same_hash_different_bytes_different_hash()
    {
        var a = FileHasher.Hash(new MemoryStream([1, 2, 3]));
        Assert.Equal(a, FileHasher.Hash(new MemoryStream([1, 2, 3])));
        Assert.NotEqual(a, FileHasher.Hash(new MemoryStream([1, 2, 4])));
        Assert.Matches("^[0-9a-f]{16}$", a);
    }

    [Fact]
    public void Copy_and_hash_in_one_pass_writes_identical_bytes()
    {
        var src = new byte[3 * 1024 * 1024 + 17];
        new Random(7).NextBytes(src);
        var dst = new MemoryStream();
        var (hash, length) = FileHasher.CopyAndHash(new MemoryStream(src), dst, new byte[1 << 20], CancellationToken.None);
        Assert.Equal(src, dst.ToArray());
        Assert.Equal(src.Length, length);
        Assert.Equal(FileHasher.Hash(new MemoryStream(src)), hash);
    }

    [Fact]
    public void A_file_hashes_like_its_bytes()
    {
        var dir = Directory.CreateTempSubdirectory("pcporter-hash");
        try
        {
            var bytes = SanityBuffer(5 * 1024 * 1024 + 3);
            var path = Path.Combine(dir.FullName, "big.bin");
            File.WriteAllBytes(path, bytes);
            Assert.Equal(FileHasher.Hash(new MemoryStream(bytes)), FileHasher.HashFile(path, CancellationToken.None));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void A_large_stream_is_hashed_in_small_pieces_never_loaded_whole()
    {
        const long size = 512L * 1024 * 1024;
        var source = new GeneratedStream(size);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var hash = FileHasher.Hash(source);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Matches("^[0-9a-f]{16}$", hash);
        Assert.Equal(size, source.Position);
        Assert.True(allocated < 8 << 20, $"hashing 512 MB allocated {allocated:N0} bytes");
        Assert.True(source.LargestRead <= 4 << 20, $"largest single read was {source.LargestRead:N0} bytes");
    }

    [Fact]
    public void Cancellation_stops_a_copy()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FileHasher.CopyAndHash(new GeneratedStream(10 << 20), Stream.Null, new byte[1 << 16], cts.Token));
    }

    /// <summary>A forward-only stream of <paramref name="length"/> pattern bytes that never exist in memory at once.</summary>
    sealed class GeneratedStream(long length) : Stream
    {
        long _pos;
        public int LargestRead { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            LargestRead = Math.Max(LargestRead, buffer.Length);
            int n = (int)Math.Min(buffer.Length, length - _pos);
            for (int i = 0; i < n; i++) buffer[i] = (byte)((_pos + i) * 31);
            _pos += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
