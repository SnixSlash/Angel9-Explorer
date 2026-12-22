using System.Runtime.ExceptionServices;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// Runs the items of a job on the thread pool and the calling thread, without allocating per
/// run (unlike <see cref="Parallel.For(int, int, Action{int})"/>). One instance serves one
/// caller at a time.
/// </summary>
/// <remarks>
/// Helpers are queued per run but may start late, even after the run is over. The state word
/// holds the run number next to the next item, so a late helper can only claim an item of the
/// run that is current when it claims it; the job of each run is kept in one of two slots by
/// run parity, and a slot is reused only two runs later, after its own run has finished.
/// </remarks>
internal sealed class Bink2Parallel : IThreadPoolWorkItem
{
    private readonly Action<int>?[] _bodies = new Action<int>?[2];
    private readonly int[] _counts = new int[2];
    private readonly int[] _pending = new int[2];
    private readonly ManualResetEventSlim _done = new(false);
    private readonly int _helpers;
    private long _state;   // run number << 32 | next item
    private int _run;
    private Exception? _error;

    public Bink2Parallel(int threads)
    {
        _helpers = Math.Max(0, threads - 1);
    }

    /// <summary>How many threads take part, the caller's included.</summary>
    public int Threads => _helpers + 1;

    /// <summary>Calls <paramref name="body"/> for 0 … <paramref name="count"/> − 1 and returns when all are done; rethrows the first exception.</summary>
    public void Run(int count, Action<int> body)
    {
        if (count <= 0)
        {
            return;
        }

        if (count == 1 || _helpers == 0)
        {
            for (int i = 0; i < count; i++)
            {
                body(i);
            }

            return;
        }

        int run = ++_run;
        int slot = run & 1;
        _bodies[slot] = body;
        _counts[slot] = count;
        _pending[slot] = count;
        _error = null;
        _done.Reset();
        Interlocked.Exchange(ref _state, (long)run << 32);
        int helpers = Math.Min(_helpers, count - 1);
        for (int i = 0; i < helpers; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        Work();
        _done.Wait();
        _bodies[slot] = null;
        if (_error is { } error)
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }

    void IThreadPoolWorkItem.Execute() => Work();

    private void Work()
    {
        while (true)
        {
            long state = Volatile.Read(ref _state);
            int slot = (int)(state >> 32) & 1;
            int item = (int)state;
            if (item >= Volatile.Read(ref _counts[slot]))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, state + 1, state) != state)
            {
                continue;
            }

            // The claim succeeded while this run was current, so its slot cannot change until
            // the item below is done.
            try
            {
                _bodies[slot]!(item);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _error, ex, null);
            }

            if (Interlocked.Decrement(ref _pending[slot]) == 0)
            {
                _done.Set();
            }
        }
    }
}
