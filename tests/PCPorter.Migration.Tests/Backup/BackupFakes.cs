using System.Collections.Concurrent;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>Thread-safe in-memory old-PC files (for the parallel copy and run tests).</summary>
sealed class MemorySource : ISourceReader
{
    readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentQueue<string> _opened = new();
    public TimeSpan OpenDelay { get; init; }
    public ConcurrentDictionary<string, Exception> Faults { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> Opened => _opened;
    public byte[] this[string path] { get => _files[path]; set => _files[path] = value; }
    public IEnumerable<string> Paths => _files.Keys.Order(StringComparer.Ordinal);

    int _inFlight, _peak;
    /// <summary>The most opens that were in progress at the same time.</summary>
    public int PeakOpens => Volatile.Read(ref _peak);

    public Stream OpenRead(string path)
    {
        _opened.Enqueue(path);
        if (OpenDelay > TimeSpan.Zero)
        {
            int now = Interlocked.Increment(ref _inFlight);
            for (int seen = Volatile.Read(ref _peak); now > seen && Interlocked.CompareExchange(ref _peak, now, seen) != seen; seen = Volatile.Read(ref _peak)) { }
            Thread.Sleep(OpenDelay);
            Interlocked.Decrement(ref _inFlight);
        }
        if (Faults.TryGetValue(path, out var e)) throw e;
        return _files.TryGetValue(path, out var data) ? new MemoryStream(data, writable: false) : throw new FileNotFoundException(path);
    }

    public static byte[] Bytes(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
}

/// <summary>The real writer, failing with a Win32 error when <see cref="FailCreate"/> says so (unplug, disk full).</summary>
sealed class FailingWriter : IFileWriter
{
    readonly FileSystemWriter _real = new();
    int _creates;
    public Func<int, string, int?> FailCreate { get; set; } = (_, _) => null;     // (create number, path) -> Win32 error
    public int Creates => Volatile.Read(ref _creates);

    public Stream CreatePartial(string partialPath)
    {
        int n = Interlocked.Increment(ref _creates);
        if (FailCreate(n, partialPath) is { } error) throw Win32(error);
        return _real.CreatePartial(partialPath);
    }
    public Stream? CreateNew(string finalPath)
    {
        if (File.Exists(finalPath)) return null;          // a top-up: the copier goes on with CreatePartial (counted there)
        int n = Interlocked.Increment(ref _creates);
        if (FailCreate(n, finalPath) is { } error) throw Win32(error);
        return _real.CreateNew(finalPath);
    }
    public void FlushToDisk(Stream stream) => _real.FlushToDisk(stream);
    public void Replace(string partialPath, string finalPath) => _real.Replace(partialPath, finalPath);
    public void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes) => _real.SetTimesAndAttributes(stream, times, attributes);
    public void Delete(string path) => _real.Delete(path);

    public static IOException Win32(int code) => new($"win32 error {code}", unchecked((int)0x80070000) | code);
}
