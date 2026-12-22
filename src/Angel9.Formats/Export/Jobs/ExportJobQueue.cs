namespace Angel9.Formats.Export.Jobs;

/// <summary>
/// The jobs in a jobs folder, run one after another in the background. A job that was running
/// when its process ended (closed, crashed) is taken up again where it was when the queue loads;
/// one the user paused waits for Resume. Jobs another process runs (the command line) are shown
/// and refreshed, not run. Thread-safe; <see cref="Changed"/> is raised on a worker thread.
/// </summary>
public sealed class ExportJobQueue : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<ExportJob> _jobs = [];
    private readonly HashSet<ExportJob> _resumed = [];
    private readonly Func<CancellationToken, Task<ExportJobEnvironment>> _environment;
    private ExportJob? _running;
    private CancellationTokenSource? _cancel;
    private ExportJobState _stopAs = ExportJobState.Paused;
    private Task _loop = Task.CompletedTask;
    private string? _status;
    private bool _disposed;

    /// <param name="environment">Gets what the next job runs with (names, textures), once per job.</param>
    public ExportJobQueue(string root, Func<CancellationToken, Task<ExportJobEnvironment>> environment)
    {
        Root = root;
        _environment = environment;
    }

    public string Root { get; }

    /// <summary>Raised when a job is added, removed or changes state, and as the running job's status changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Every job, oldest first.</summary>
    public IReadOnlyList<ExportJob> Jobs
    {
        get
        {
            lock (_gate)
            {
                return [.. _jobs];
            }
        }
    }

    /// <summary>The job this queue is running, if any.</summary>
    public ExportJob? Running
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    /// <summary>What the running job does before its items flow ("Reading the index…"), or null.</summary>
    public string? Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>True for a job taken up again after its process ended mid-run.</summary>
    public bool WasResumed(ExportJob job)
    {
        lock (_gate)
        {
            return _resumed.Contains(job);
        }
    }

    /// <summary>Reads the jobs folder, and starts on what was running or waiting.</summary>
    public void Load()
    {
        List<ExportJob> found = ExportJob.LoadAll(Root);
        lock (_gate)
        {
            foreach (ExportJob job in found)
            {
                if (_jobs.Any(j => j.Id == job.Id))
                {
                    continue;
                }

                if (job.State == ExportJobState.Running && !job.IsLockedElsewhere())
                {
                    _resumed.Add(job); // its process ended without stopping it
                }

                _jobs.Add(job);
            }
        }

        Raise();
        Kick();
    }

    /// <summary>Picks up jobs other processes made, and their progress.</summary>
    public void Refresh()
    {
        HashSet<string> known;
        ExportJob? running;
        lock (_gate)
        {
            known = [.. _jobs.Select(j => j.Id)];
            running = _running;
        }

        foreach (ExportJob job in Jobs)
        {
            if (job != running && (job.State == ExportJobState.Running || job.IsLockedElsewhere()))
            {
                job.Refresh();
            }
        }

        if (Directory.Exists(Root) && Directory.EnumerateDirectories(Root).Any(d => !known.Contains(Path.GetFileName(d))))
        {
            Load();
        }
        else
        {
            Raise();
        }
    }

    /// <summary>Adds a job made by <see cref="ExportJobPlanner"/>; it runs once the jobs before it are done.</summary>
    public void Add(ExportJob job)
    {
        lock (_gate)
        {
            _jobs.Add(job);
        }

        Raise();
        Kick();
    }

    /// <summary>Stops a job so it can resume later.</summary>
    public void Pause(ExportJob job) => Stop(job, ExportJobState.Paused);

    /// <summary>Stops a job for good.</summary>
    public void Cancel(ExportJob job) => Stop(job, ExportJobState.Cancelled);

    /// <summary>Puts a paused or failed job back in line.</summary>
    public void Resume(ExportJob job)
    {
        if (job.State is ExportJobState.Paused or ExportJobState.Failed or ExportJobState.Queued)
        {
            job.SetState(ExportJobState.Queued);
            Raise();
            Kick();
        }
    }

    /// <summary>Stops the job if it runs and forgets it (its folder goes; what it exported stays).</summary>
    public async Task RemoveAsync(ExportJob job)
    {
        Task wait = Task.CompletedTask;
        lock (_gate)
        {
            if (_running == job)
            {
                _stopAs = ExportJobState.Cancelled;
                _cancel?.Cancel();
                wait = _loop;
            }
        }

        await wait.ConfigureAwait(false);
        if (job.IsLockedElsewhere())
        {
            throw new InvalidOperationException("Another Angel9 is running this job; stop it there first.");
        }

        lock (_gate)
        {
            _jobs.Remove(job);
            _resumed.Remove(job);
        }

        job.Delete();
        Raise();
    }

    /// <summary>Stops the running job without changing its state, so it resumes next time; for closing the app.</summary>
    public Task StopForExitAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _stopAs = ExportJobState.Running;
            _cancel?.Cancel();
            return _loop;
        }
    }

    public void Dispose()
    {
        Task loop = StopForExitAsync();
        try
        {
            loop.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }

    private void Stop(ExportJob job, ExportJobState state)
    {
        lock (_gate)
        {
            if (_running == job)
            {
                _stopAs = state;
                _cancel?.Cancel();
                return;
            }
        }

        if (job.State is ExportJobState.Queued or ExportJobState.Paused or ExportJobState.Running or ExportJobState.Failed && !job.IsLockedElsewhere())
        {
            job.SetState(state);
            lock (_gate)
            {
                _resumed.Remove(job);
            }

            Raise();
        }
    }

    /// <summary>Starts the next job if none runs.</summary>
    private void Kick()
    {
        lock (_gate)
        {
            if (_disposed || _running is not null)
            {
                return;
            }

            ExportJob? next = _jobs.FirstOrDefault(j =>
                (j.State is ExportJobState.Queued || (j.State == ExportJobState.Running && _resumed.Contains(j))) && !j.IsLockedElsewhere());
            if (next is null)
            {
                return;
            }

            _running = next;
            _cancel = new CancellationTokenSource();
            _stopAs = ExportJobState.Paused;
            _status = null;
            CancellationToken token = _cancel.Token;
            _loop = Task.Run(() => RunAsync(next, token));
        }
    }

    private async Task RunAsync(ExportJob job, CancellationToken cancellationToken)
    {
        ExportJobState reached;
        bool busy = false;
        try
        {
            ExportJobEnvironment environment = await _environment(cancellationToken).ConfigureAwait(false);
            var status = new Progress(this);
            reached = await ExportJobRunner.RunAsync(job, environment, status, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            reached = ExportJobState.Running;
        }
        catch (ExportJobBusyException)
        {
            // Another process took it first (the command line); it is shown, not run here.
            reached = job.State;
            busy = true;
        }

        bool next;
        lock (_gate)
        {
            if (!busy && reached == ExportJobState.Running && _stopAs != ExportJobState.Running)
            {
                job.SetState(_stopAs); // stopped by the user
            }

            _resumed.Remove(job);
            _running = null;
            _cancel?.Dispose();
            _cancel = null;
            _status = null;
            next = !_disposed;
        }

        Raise();
        if (next)
        {
            Kick();
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed class Progress(ExportJobQueue queue) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (queue._gate)
            {
                queue._status = value;
            }

            queue.Raise();
        }
    }
}
