using System.Diagnostics;
using Angel9.Render.Gpu;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;

namespace Angel9.Render.Rendering;

/// <summary>
/// A GPU view on a native window, drawn on its own thread. It draws when something changes
/// (camera, scene, settings, size, arriving content), or every frame while flying or when
/// <see cref="Continuous"/> is on, so an idle view costs nothing. Every member is safe to call
/// from the UI thread.
/// </summary>
public sealed unsafe class RenderView : IDisposable
{
    private static readonly TimeSpan StatsInterval = TimeSpan.FromMilliseconds(250);

    private readonly GpuDevice _device;
    private readonly GpuSurface _surface;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _gate = new();
    private volatile bool _stopping;
    private volatile bool _dirty = true;
    private RenderScene? _pendingScene;
    private bool _sceneChanged;
    private bool _frameScene;
    private int _width, _height;
    private RenderSettings _settings = RenderSettings.Default;
    private SceneRenderer? _renderer;
    private (int X, int Y, TaskCompletionSource<PickResult?> Done)? _pick;

    /// <param name="window">The native window to draw into; it must outlive this view.</param>
    /// <param name="camera">A camera to keep using (a view made again for the same control keeps its place).</param>
    /// <exception cref="InvalidOperationException">The window cannot take a GPU surface.</exception>
    public RenderView(GpuDevice device, NativeWindow window, int width, int height, CameraRig? camera = null)
    {
        _device = device;
        Camera = camera ?? new CameraRig();
        _surface = GpuSurface.Create(device, window);
        (_width, _height) = (Math.Max(1, width), Math.Max(1, height));
        _thread = new Thread(Run) { IsBackground = true, Name = "Angel9 render" };
        _thread.Start();
    }

    public CameraRig Camera { get; }

    public GpuDevice Device => _device;

    /// <summary>Draw every frame, not only on change (the benchmark).</summary>
    public bool Continuous
    {
        get;
        set
        {
            field = value;
            Invalidate();
        }
    }

    public RenderSettings Settings
    {
        get
        {
            lock (_gate)
            {
                return _settings;
            }
        }

        set
        {
            lock (_gate)
            {
                _settings = value;
            }

            Invalidate();
        }
    }

    public FrameStats Stats { get; private set; } = FrameStats.Empty;

    /// <summary>Problems loading the scene's content (textures that could not be read, and so on).</summary>
    public IReadOnlyList<string> Problems => _renderer?.Problems ?? [];

    /// <summary>Raised on the render thread about four times a second while frames are drawn.</summary>
    public event Action<FrameStats>? StatsUpdated;

    /// <summary>Raised on the render thread if the GPU or the surface is lost for good; the view stops.</summary>
    public event Action<string>? Failed;

    /// <summary>
    /// Raised on the render thread before each frame with the seconds since the last one: the
    /// place to move things in step with the frames (an animation, while <see cref="Continuous"/> is on).
    /// </summary>
    public event Action<double>? FrameStarting;

    /// <summary>Shows a scene; with <paramref name="frame"/> the camera frames it.</summary>
    public void SetScene(RenderScene? scene, bool frame)
    {
        lock (_gate)
        {
            _pendingScene = scene;
            _sceneChanged = true;
            _frameScene |= frame;
        }

        Invalidate();
    }

    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            (_width, _height) = (Math.Max(1, width), Math.Max(1, height));
        }

        Invalidate();
    }

    /// <summary>Asks for a frame.</summary>
    public void Invalidate()
    {
        _dirty = true;
        _wake.Set();
    }

    /// <summary>
    /// What the next frame draws at a pixel of the view (device pixels, top-left origin); null
    /// where only background shows. A newer request replaces one not yet answered.
    /// </summary>
    public Task<PickResult?> PickAsync(int x, int y)
    {
        var done = new TaskCompletionSource<PickResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pick?.Done.TrySetResult(null);
            _pick = (x, y, done);
        }

        Invalidate();
        return done.Task;
    }

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        _wake.Set();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        _wake.Dispose();
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        TimeSpan lastFrame = clock.Elapsed, statsStart = clock.Elapsed;
        int frames = 0, cameraVersion = -1;
        double cpuTotal = 0;
        bool idle = false;
        FrameStats? last = null;
        try
        {
            _renderer = new SceneRenderer(_device);
            _renderer.ContentArrived += Invalidate;
            while (!_stopping)
            {
                if (!_dirty && !Camera.IsMoving && !Continuous && Camera.Version == cameraVersion)
                {
                    if (frames > 0 && last is not null)
                    {
                        // The burst of frames is over: report it, then sleep until something changes.
                        Publish(last with { FramesPerSecond = 0 });
                    }

                    _wake.WaitOne(500);
                    idle = true;
                    continue;
                }

                if (idle)
                {
                    // A new burst: measure the frame rate from here, not from before the pause.
                    (statsStart, lastFrame, idle) = (clock.Elapsed, clock.Elapsed, false);
                }

                _dirty = false;
                if (_device.IsLost)
                {
                    Failed?.Invoke(_device.LostReason ?? "The GPU was lost.");
                    return;
                }

                TimeSpan now = clock.Elapsed;
                double elapsed = (now - lastFrame).TotalSeconds;
                Camera.Update((float)elapsed);
                lastFrame = now;
                FrameStarting?.Invoke(elapsed);
                cameraVersion = Camera.Version;
                if (DrawFrame(out double cpu) is not { } stats)
                {
                    continue;
                }

                last = stats;
                cpuTotal += cpu;
                frames++;
                TimeSpan window = clock.Elapsed - statsStart;
                if (window >= StatsInterval)
                {
                    Publish(stats with { FramesPerSecond = frames / window.TotalSeconds });
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException)
        {
            Failed?.Invoke(ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _pick?.Done.TrySetResult(null);
                _pick = null;
            }

            _renderer?.Dispose();
            _surface.Dispose();
        }

        void Publish(FrameStats stats)
        {
            Stats = stats with { CpuMilliseconds = cpuTotal / Math.Max(1, frames) };
            StatsUpdated?.Invoke(Stats);
            (frames, cpuTotal, statsStart) = (0, 0, clock.Elapsed);
        }
    }

    /// <param name="cpuMilliseconds">Time spent culling, encoding and submitting the frame; not waiting for a swap-chain image or to present.</param>
    private FrameStats? DrawFrame(out double cpuMilliseconds)
    {
        cpuMilliseconds = 0;
        RenderSettings settings;
        int width, height;
        lock (_gate)
        {
            if (_sceneChanged)
            {
                _renderer!.SetScene(_pendingScene);
                if (_frameScene && _pendingScene is { } scene)
                {
                    Camera.Frame(scene.Bounds());
                }

                (_sceneChanged, _frameScene) = (false, false);
            }

            settings = _settings;
            (width, height) = (_width, _height);
        }

        _surface.Configure(width, height, settings.VSync);
        Texture* texture = _surface.Acquire(out SurfaceGetCurrentTextureStatus status);
        if (texture is null)
        {
            switch (status)
            {
                case SurfaceGetCurrentTextureStatus.Outdated or SurfaceGetCurrentTextureStatus.Lost or SurfaceGetCurrentTextureStatus.Timeout:
                    _surface.Invalidate();
                    _dirty = true;
                    Thread.Sleep(1);
                    return null;
                default:
                    Failed?.Invoke($"The window's GPU surface failed: {status}.");
                    _stopping = true;
                    return null;
            }
        }

        TextureView* view = _device.Api.TextureCreateView(texture, null);
        try
        {
            long start = Stopwatch.GetTimestamp();
            CameraView camera = Camera.View(width / (float)height);
            FrameStats stats = _renderer!.Render(view, _surface.Format, width, height, camera, settings);
            cpuMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _surface.Present();

            // A pick asked for: what this frame drew under the pixel.
            (int X, int Y, TaskCompletionSource<PickResult?> Done)? pick;
            lock (_gate)
            {
                pick = _pick;
                _pick = null;
            }

            if (pick is { } request)
            {
                try
                {
                    request.Done.TrySetResult(_renderer.Pick(request.X, request.Y, width, height, camera, settings));
                }
                catch (InvalidOperationException ex)
                {
                    request.Done.TrySetException(ex);
                }
            }

            return stats;
        }
        finally
        {
            _device.Api.TextureViewRelease(view);
            _device.Api.TextureRelease(texture);
        }
    }
}
