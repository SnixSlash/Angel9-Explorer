namespace Angel9.App.Controls;

/// <summary>
/// Gives memory back to the system once a burst of loading is over. Streaming a district reads
/// gigabytes of short-lived large arrays (assembled resources, meshes, textures on their way to
/// the GPU); the garbage collector keeps the memory they took committed long after they are gone
/// (measured on the full game: 3.0 GB committed for a 1.4 GB heap). An aggressive collection,
/// once the view is idle, hands it back (about 200 ms, while nothing is drawn).
/// </summary>
internal static class MemoryTrim
{
    /// <summary>Committed beyond the live heap before a trim is worth its pause.</summary>
    public const long Threshold = 768L << 20;

    private static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(30);
    private static long _last = long.MinValue / 2;
    private static int _running;

    /// <summary>
    /// Trims in the background if enough memory is held for nothing and the last trim was a while
    /// ago. When it is too soon after the last one, returns how long to wait before asking again
    /// (the view may stay idle for good, and nothing else would ask); otherwise null.
    /// </summary>
    public static TimeSpan? AfterLoading()
    {
        if (Volatile.Read(ref _running) != 0)
        {
            return null;
        }

        long now = Environment.TickCount64;
        long since = now - Interlocked.Read(ref _last);
        if (since < (long)MinimumGap.TotalMilliseconds)
        {
            return TimeSpan.FromMilliseconds((long)MinimumGap.TotalMilliseconds - since + 100);
        }

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.TotalCommittedBytes - GC.GetTotalMemory(forceFullCollection: false) < Threshold)
        {
            return null;
        }

        Interlocked.Exchange(ref _last, now);
        Interlocked.Exchange(ref _running, 1);
        _ = Task.Run(() =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });
        return null;
    }
}
