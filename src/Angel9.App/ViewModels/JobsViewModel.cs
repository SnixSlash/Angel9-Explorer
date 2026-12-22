using System.Collections.ObjectModel;
using Angel9.Core.Archives;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Angel9.App.ViewModels;

/// <summary>
/// The Jobs panel: batch exports kept in the jobs folder, one running at a time in the background.
/// A job that was running when the app closed carries on when the panel is first made; one the
/// user paused waits. Jobs the command line runs show here too. Progress is read from the jobs'
/// counters twice a second, so the UI thread does a few property sets at most.
/// </summary>
public sealed partial class JobsViewModel : ObservableObject, IDisposable
{
    private const int TickMilliseconds = 500;
    private const int RefreshTicks = 6;

    private readonly MainViewModel? _main;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly ExportJobQueue _queue;
    private readonly Timer _timer;
    private int _ticks;
    private int _changed;
    private bool _disposed;

    /// <param name="main">Where jobs take names, textures and open archives' indexes from; null for none.</param>
    public JobsViewModel(string root, MainViewModel? main, Func<CancellationToken, Task<ExportJobEnvironment>>? environment = null)
    {
        _main = main;
        Root = root;
        _queue = new ExportJobQueue(root, environment ?? EnvironmentAsync);
        _queue.Changed += (_, _) => Interlocked.Exchange(ref _changed, 1);
        _queue.Load();
        Sync();
        _timer = new Timer(_ => Tick(), null, TickMilliseconds, TickMilliseconds);
    }

    public string Root { get; }

    public ObservableCollection<JobRowViewModel> Rows { get; } = [];

    /// <summary>One line for the status bar: what runs and how far, or what waits; empty with no jobs.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    /// <summary>The running job's progress, 0–100.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    public bool HasJobs => Rows.Count > 0;

    public bool HasFinished => Rows.Any(r => r.IsFinished);

    /// <summary>Adds a job made by <see cref="ExportJobPlanner"/>; it starts once those before it are done.</summary>
    public void Add(ExportJob job)
    {
        _queue.Add(job);
        Sync();
    }

    public void Pause(JobRowViewModel row) => _queue.Pause(row.Job);

    public void Resume(JobRowViewModel row) => _queue.Resume(row.Job);

    public void Cancel(JobRowViewModel row) => _queue.Cancel(row.Job);

    /// <summary>Forgets a job (its folder goes, what it exported stays); a message if it cannot be.</summary>
    public async Task<string?> RemoveAsync(JobRowViewModel row)
    {
        try
        {
            await _queue.RemoveAsync(row.Job);
            Sync();
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>Forgets every finished job.</summary>
    public async Task ClearFinishedAsync()
    {
        foreach (JobRowViewModel row in Rows.Where(r => r.IsFinished).ToList())
        {
            await RemoveAsync(row);
        }
    }

    /// <summary>Brings the rows up to date with the queue; called on the UI thread.</summary>
    public void Sync()
    {
        IReadOnlyList<ExportJob> jobs = _queue.Jobs;
        ExportJob? running = _queue.Running;
        for (int i = Rows.Count - 1; i >= 0; i--)
        {
            if (!jobs.Contains(Rows[i].Job))
            {
                Rows.RemoveAt(i);
            }
        }

        // Newest first.
        for (int i = 0; i < jobs.Count; i++)
        {
            ExportJob job = jobs[jobs.Count - 1 - i];
            int at = IndexOfRow(job);
            if (at < 0)
            {
                Rows.Insert(Math.Min(i, Rows.Count), new JobRowViewModel(job, this));
            }
            else if (at != i && i < Rows.Count)
            {
                Rows.Move(at, i);
            }
        }

        foreach (JobRowViewModel row in Rows)
        {
            row.Update(row.Job == running, _queue.WasResumed(row.Job), row.Job == running ? _queue.Status : null);
        }

        JobRowViewModel? active = Rows.FirstOrDefault(r => r.IsRunning) ?? Rows.FirstOrDefault(r => r.IsExternal);
        IsRunning = active is not null;
        Progress = active?.Progress ?? 0;
        int waiting = Rows.Count(r => r.Job.State is ExportJobState.Queued or ExportJobState.Paused);
        Summary = active is not null ? $"Exporting {active.ShortTitle}: {active.Counts}" + (waiting > 0 ? $" · {waiting} more waiting" : string.Empty)
            : waiting > 0 ? $"{waiting} export job{(waiting == 1 ? string.Empty : "s")} waiting"
            : Rows.Count > 0 ? Finished()
            : string.Empty;
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasFinished));
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Task stopping = _queue.StopForExitAsync();
        try
        {
            // A job left running carries on at the next start; do not hold up closing for long.
            stopping.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }


    /// <summary>"2 export jobs done, 1 cancelled": the jobs no longer running, by how they ended.</summary>
    private string Finished()
    {
        int done = Rows.Count(r => r.Job.State == ExportJobState.Done);
        int cancelled = Rows.Count(r => r.Job.State == ExportJobState.Cancelled);
        int failed = Rows.Count(r => r.Job.State == ExportJobState.Failed);
        var parts = new List<string>();
        if (done > 0)
        {
            parts.Add($"{done} done");
        }

        if (cancelled > 0)
        {
            parts.Add($"{cancelled} cancelled");
        }

        if (failed > 0)
        {
            parts.Add($"{failed} failed");
        }

        int count = done + cancelled + failed;
        return parts.Count == 0 ? string.Empty : $"{count} export job{(count == 1 ? string.Empty : "s")}: {string.Join(", ", parts)}";
    }
    private int IndexOfRow(ExportJob job)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].Job == job)
            {
                return i;
            }
        }

        return -1;
    }

    private void Tick()
    {
        if (_disposed)
        {
            return;
        }

        // Every few seconds, look for jobs and progress from other processes (the command line).
        if (++_ticks % RefreshTicks == 0)
        {
            _queue.Refresh();
        }

        bool changed = Interlocked.Exchange(ref _changed, 0) == 1;
        if (changed || _queue.Running is not null || _ticks % RefreshTicks == 0)
        {
            OnUi(Sync);
        }
    }

    private void OnUi(Action action)
    {
        if (_ui is null)
        {
            action();
        }
        else
        {
            _ui.Post(_ => action(), null);
        }
    }

    private Task<T> OnUiAsync<T>(Func<T> function)
    {
        if (_ui is null)
        {
            return Task.FromResult(function());
        }

        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(
            _ =>
            {
                try
                {
                    done.SetResult(function());
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            },
            null);
        return done.Task;
    }

    /// <summary>Names, the app's texture sources (pools near the open archives) and the open archives' indexes.</summary>
    private async Task<ExportJobEnvironment> EnvironmentAsync(CancellationToken cancellationToken)
    {
        if (_main is not { } main)
        {
            return new ExportJobEnvironment();
        }

        (Core.Naming.NameDictionary names, Dictionary<string, ArchiveIndex> indexes) = await OnUiAsync(() =>
            (main.Names, main.Files.Where(f => f.IsArchive && f.Index is not null).ToDictionary(f => f.Path, f => f.Index!, StringComparer.OrdinalIgnoreCase)));
        await main.Textures.BuildPendingAsync().WaitAsync(cancellationToken);
        return new ExportJobEnvironment
        {
            Names = names,
            Textures = main.Textures,
            KnownIndex = path => indexes.GetValueOrDefault(path),
        };
    }
}

/// <summary>One job in the Jobs panel.</summary>
public sealed partial class JobRowViewModel : ObservableObject
{
    private readonly JobsViewModel _owner;
    private long _runStart;
    private int _runStartDone = -1;

    public JobRowViewModel(ExportJob job, JobsViewModel owner)
    {
        Job = job;
        _owner = owner;
        Title = job.Info.Title;
        Description = job.Info.Description;
        Formats = $"{Format(job.Info.Models)} models, {(job.Info.Textures == TextureFileFormat.Png ? "PNG" : "DDS")} textures";
        Output = job.Info.Output;
    }

    public ExportJob Job { get; }

    public string Title { get; }

    /// <summary>The title without "Export ", for the status bar.</summary>
    public string ShortTitle => Title.StartsWith("Export ", StringComparison.Ordinal) ? Title[7..] : Title;

    public string Description { get; }

    public string Formats { get; }

    public string Output { get; }

    /// <summary>"Running", "Paused", "Done in 4 min"…</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = string.Empty;

    /// <summary>"1,234 of 5,000 · 2 failed · 340 MB written · about 3 min left".</summary>
    [ObservableProperty]
    public partial string Counts { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    /// <summary>Run by another Angel9 (the command line).</summary>
    [ObservableProperty]
    public partial bool IsExternal { get; private set; }

    [ObservableProperty]
    public partial bool CanPause { get; private set; }

    [ObservableProperty]
    public partial bool CanResume { get; private set; }

    [ObservableProperty]
    public partial bool CanCancel { get; private set; }

    [ObservableProperty]
    public partial bool IsFinished { get; private set; }

    [ObservableProperty]
    public partial bool HasFailures { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    /// <summary>Set by the view to open folders; null in tests.</summary>
    public static Func<string, Task>? Reveal { get; set; }

    internal void Update(bool running, bool resumed, string? status)
    {
        ExportJobState state = Job.State;
        bool external = !running && state == ExportJobState.Running && !resumed && Job.IsLockedElsewhere();
        IsRunning = running;
        IsExternal = external;
        int done = Job.Done, total = Job.Total, failed = Job.Failed;
        Progress = total == 0 ? 100 : 100.0 * done / total;
        if (running || external)
        {
            if (_runStartDone < 0)
            {
                (_runStart, _runStartDone) = (Environment.TickCount64, done);
            }
        }
        else
        {
            _runStartDone = -1;
        }

        StateText = running ? (string.IsNullOrEmpty(status) ? (resumed ? "Running again after a restart" : "Running") : status)
            : external ? "Running in another Angel9 (the command line)"
            : state switch
            {
                ExportJobState.Queued => "Waiting for its turn",
                ExportJobState.Running => "Stopped when Angel9 closed; resumes next",
                ExportJobState.Paused => "Paused",
                ExportJobState.Done => Job.Info.FinishedUtc is { } finished ? $"Done {finished.ToLocalTime():g}" : "Done",
                ExportJobState.Failed => "Failed",
                _ => "Cancelled",
            };
        string counts = $"{done:N0} of {total:N0}";
        if (failed > 0)
        {
            counts += $" · {failed:N0} failed";
        }

        (int files, long bytes) = Job.Written;
        if (files > 0)
        {
            counts += $" · {Format(bytes)} written";
        }

        if ((running || external) && _runStartDone >= 0 && done > _runStartDone)
        {
            double seconds = (Environment.TickCount64 - _runStart) / 1000.0;
            double rate = (done - _runStartDone) / Math.Max(0.5, seconds);
            if (seconds > 3 && rate > 0)
            {
                counts += $" · {Left(TimeSpan.FromSeconds((total - done) / rate))} left";
            }
        }

        Counts = counts;
        CanPause = running || state == ExportJobState.Queued;
        CanResume = !running && !external && state is ExportJobState.Paused or ExportJobState.Failed;
        CanCancel = !external && state is ExportJobState.Queued or ExportJobState.Running or ExportJobState.Paused or ExportJobState.Failed;
        IsFinished = !running && !external && state is ExportJobState.Done or ExportJobState.Cancelled;
        HasFailures = failed > 0;
        Error = Job.Info.Error;
    }

    [RelayCommand]
    private void Pause() => _owner.Pause(this);

    [RelayCommand]
    private void Resume() => _owner.Resume(this);

    [RelayCommand]
    private void Cancel() => _owner.Cancel(this);

    [RelayCommand]
    private async Task Remove()
    {
        if (await _owner.RemoveAsync(this) is { } problem)
        {
            Error = problem;
        }
    }

    [RelayCommand]
    private async Task OpenFolder()
    {
        if (Reveal is { } reveal && Directory.Exists(Output))
        {
            await reveal(Output);
        }
    }

    [RelayCommand]
    private async Task OpenFailures()
    {
        if (Reveal is { } reveal && File.Exists(Job.FailuresPath))
        {
            await reveal(Job.FailuresPath);
        }
    }

    private static string Format(ModelFileFormat format) => format switch { ModelFileFormat.Fbx => "FBX", ModelFileFormat.Obj => "OBJ", _ => "GLB" };

    private static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    private static string Left(TimeSpan time) => time.TotalMinutes switch
    {
        < 1 => "under a minute",
        < 90 => $"about {Math.Ceiling(time.TotalMinutes):0} min",
        _ => $"about {time.TotalHours:0.0} h",
    };
}
