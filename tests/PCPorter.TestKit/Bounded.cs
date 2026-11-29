using Xunit;

namespace PCPorter.TestKit;

/// <summary>
/// Task 7.2: runs a parser on hostile input on a thread of its own, which must end within a time limit and allocate
/// at most a stated number of bytes (GC.GetAllocatedBytesForCurrentThread, so other tests running at the same time do
/// not count). What it threw is returned, for the test to check against what its callers catch.
/// </summary>
public static class Bounded
{
    public const long MB = 1 << 20;

    /// <summary>
    /// A hang guard, not a speed test: every case takes well under a second alone, but the full level runs the Live
    /// tests alongside and one case once needed more than 10 s there.
    /// </summary>
    public const int HangSeconds = 30;

    /// <summary>Runs <paramref name="parse"/>; fails on a timeout or when it allocates more than <paramref name="maxBytes"/>.</summary>
    /// <returns>What it threw; null when it returned.</returns>
    public static Exception? Run(Action parse, long maxBytes, int seconds = HangSeconds) => Measure(parse, maxBytes, seconds).Thrown;

    /// <summary>Like <see cref="Run"/>, and also returns how many bytes it allocated (for the report of a big input).</summary>
    public static (Exception? Thrown, long Allocated) Measure(Action parse, long maxBytes, int seconds = HangSeconds)
    {
        Exception? thrown = null;
        long allocated = 0;
        var thread = new Thread(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            try { parse(); }
            catch (Exception e) { thrown = e; }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }) { IsBackground = true, Name = "hostile input" };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(seconds)), $"The parser was still running after {seconds} s.");
        Assert.True(allocated <= maxBytes, $"The parser allocated {allocated:N0} bytes; at most {maxBytes:N0} were expected.");
        return (thrown, allocated);
    }

    /// <summary>Runs <paramref name="parse"/>: it may return, or throw one of <paramref name="allowed"/> (or a subclass); anything else fails.</summary>
    public static Exception? Allows(Action parse, long maxBytes, params Type[] allowed)
    {
        var e = Run(parse, maxBytes);
        if (e is not null && !allowed.Any(t => t.IsInstanceOfType(e)))
            Assert.Fail($"Threw {e.GetType().Name} ({e.Message}), which its callers do not catch; expected nothing or {string.Join(", ", allowed.Select(t => t.Name))}.\n{e.StackTrace}");
        return e;
    }

    /// <summary>Runs <paramref name="parse"/>: it must throw <typeparamref name="T"/> (or a subclass).</summary>
    public static T Refuses<T>(Action parse, long maxBytes) where T : Exception
    {
        var e = Run(parse, maxBytes);
        return e as T ?? throw new Xunit.Sdk.XunitException(e is null
            ? $"Expected {typeof(T).Name}, but the input was accepted."
            : $"Expected {typeof(T).Name}, but it threw {e.GetType().Name} ({e.Message}).\n{e.StackTrace}");
    }

    /// <summary>
    /// Runs <paramref name="parse"/> on every case on one thread (all within the time limit): each may return or throw
    /// one of <paramref name="allowed"/>, and each may allocate at most <paramref name="maxBytesEach"/>.
    /// </summary>
    public static void Each<T>(IEnumerable<T> cases, Action<T> parse, long maxBytesEach, params Type[] allowed)
    {
        var failures = new List<string>();
        var error = Run(() =>
        {
            foreach (var c in cases)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                try { parse(c); }
                catch (Exception e) when (allowed.Any(t => t.IsInstanceOfType(e))) { }
                catch (Exception e) { failures.Add($"{Show(c)}: {e.GetType().Name} ({e.Message})\n{e.StackTrace}"); }
                long used = GC.GetAllocatedBytesForCurrentThread() - before;
                if (used > maxBytesEach) failures.Add($"{Show(c)}: allocated {used:N0} bytes");
                if (failures.Count >= 5) return;
            }
        }, long.MaxValue, seconds: HangSeconds);
        Assert.Null(error);
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    static string Show<T>(T c) => c is byte[] b ? Convert.ToHexString(b.AsSpan(0, Math.Min(b.Length, 40))) : c?.ToString() is { } s ? (s.Length > 80 ? s[..80] + "..." : s) : "null";

    /// <summary>Every prefix of <paramref name="text"/> (a file cut short anywhere), at most <paramref name="max"/> of them spread evenly.</summary>
    public static IEnumerable<string> Truncations(string text, int max = 400)
    {
        int step = Math.Max(1, text.Length / max);
        for (int n = 0; n < text.Length; n += step) yield return text[..n];
    }

    /// <summary>Random bytes and random printable text, seeded so a failure repeats.</summary>
    public static IEnumerable<byte[]> Garbage(int count = 200, int maxLength = 300, int seed = 72)
    {
        var rng = new Random(seed);
        const string Json = "{}[]\":,0123456789.-+eEtrufalsn \\/u\n";
        for (int i = 0; i < count; i++)
        {
            var b = new byte[rng.Next(0, maxLength)];
            if (i % 2 == 0) rng.NextBytes(b);
            else for (int k = 0; k < b.Length; k++) b[k] = (byte)Json[rng.Next(Json.Length)];
            yield return b;
        }
    }
}
