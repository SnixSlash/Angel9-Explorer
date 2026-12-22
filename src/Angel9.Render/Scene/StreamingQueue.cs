namespace Angel9.Render.Scene;

/// <summary>
/// Loads things in the background in priority order (lower first, for example distance to the
/// camera) and hands the results back for the render thread to upload a few at a time. Asking
/// again for something already waiting only updates its priority; asking for something loaded
/// or loading does nothing. Loads that throw or return null are reported as failed.
/// </summary>
public sealed class StreamingQueue<TKey, TData> : IDisposable
    where TKey : notnull
    where TData : class
{
    private readonly Func<TKey, CancellationToken, TData?> _load;
    private readonly object _gate = new();
    private readonly PriorityQueue<TKey, float> _waiting = new();
    private readonly Dictionary<TKey, float> _priorities = [];
    private readonly HashSet<TKey> _loading = [];
    private readonly Queue<(TKey Key, TData? Data, Exception? Error)> _done = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread[] _workers;
    private readonly SemaphoreSlim _signal = new(0);

    public StreamingQueue(Func<TKey, CancellationToken, TData?> load, int workers = 2, string name = "Angel9 streaming")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workers, 1);
        _load = load;
        _workers = new Thread[workers];
        for (int i = 0; i < workers; i++)
        {
            _workers[i] = new Thread(Work) { IsBackground = true, Name = $"{name} {i + 1}", Priority = ThreadPriority.BelowNormal };
            _workers[i].Start();
        }
    }

    /// <summary>Raised on a worker thread after each load finishes, so the render thread can wake up.</summary>
    public event Action? Loaded;

    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _priorities.Count;
            }
        }
    }

    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _loading.Count;
            }
        }
    }

    /// <summary>
    /// Asks for something, or moves a waiting request to a new priority (better or worse: a
    /// camera moving away makes things less urgent).
    /// </summary>
    public void Request(TKey key, float priority)
    {
        bool added;
        lock (_gate)
        {
            if (_loading.Contains(key))
            {
                return;
            }

            added = !_priorities.TryGetValue(key, out float old);
            if (!added && old == priority)
            {
                return;
            }

            // PriorityQueue cannot reprioritise; the stale entry is skipped when it surfaces.
            _priorities[key] = priority;
            _waiting.Enqueue(key, priority);
            CompactLocked();
        }

        if (added)
        {
            _signal.Release();
        }
    }

    /// <summary>Forgets a request that has not started.</summary>
    public void Cancel(TKey key)
    {
        lock (_gate)
        {
            _priorities.Remove(key);
        }
    }

    /// <summary>Forgets every waiting request <paramref name="keep"/> turns down; returns how many went.</summary>
    public int Prune(Func<TKey, bool> keep)
    {
        lock (_gate)
        {
            List<TKey>? gone = null;
            foreach (TKey key in _priorities.Keys)
            {
                if (!keep(key))
                {
                    (gone ??= []).Add(key);
                }
            }

            foreach (TKey key in gone ?? [])
            {
                _priorities.Remove(key);
            }

            CompactLocked();
            return gone?.Count ?? 0;
        }
    }

    // Stale heap entries pile up when priorities keep changing: rebuild once they outnumber the live ones.
    private void CompactLocked()
    {
        if (_waiting.Count > 64 && _waiting.Count > _priorities.Count * 4)
        {
            _waiting.Clear();
            foreach ((TKey key, float priority) in _priorities)
            {
                _waiting.Enqueue(key, priority);
            }
        }
    }

    /// <summary>Takes up to <paramref name="max"/> finished loads; failed ones have no data and say why.</summary>
    public int TakeLoaded(List<(TKey Key, TData? Data, Exception? Error)> output, int max)
    {
        lock (_gate)
        {
            int taken = 0;
            while (taken < max && _done.TryDequeue(out var item))
            {
                output.Add(item);
                taken++;
            }

            return taken;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _signal.Release(_workers.Length);
        foreach (Thread worker in _workers)
        {
            worker.Join(TimeSpan.FromSeconds(2));
        }

        _stop.Dispose();
        _signal.Dispose();
    }

    private void Work()
    {
        CancellationToken token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                _signal.Wait(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!TryStart(out TKey key))
            {
                continue;
            }

            TData? data = null;
            Exception? error = null;
            try
            {
                data = _load(key, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            lock (_gate)
            {
                _loading.Remove(key);
                _done.Enqueue((key, data, error));
            }

            Loaded?.Invoke();
        }
    }

    private bool TryStart(out TKey key)
    {
        lock (_gate)
        {
            while (_waiting.TryDequeue(out key!, out float priority))
            {
                // Skip entries that were cancelled or re-queued at a better priority.
                if (_priorities.TryGetValue(key, out float current) && current == priority)
                {
                    _priorities.Remove(key);
                    _loading.Add(key);
                    return true;
                }
            }

            return false;
        }
    }
}
