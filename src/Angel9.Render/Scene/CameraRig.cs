using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

public enum CameraMode
{
    /// <summary>Around a target: drag to orbit, right-drag to pan, wheel to zoom.</summary>
    Orbit,

    /// <summary>Free flight: WASD and Q/E to move, drag to look, wheel for speed.</summary>
    Fly,
}

/// <summary>
/// The camera of one view and the input that moves it. The UI thread feeds input; the render
/// thread calls <see cref="Update"/> each frame with the time since the last, so flying is as
/// smooth as the frame rate. Thread-safe.
/// </summary>
public sealed class CameraRig
{
    private readonly Lock _gate = new();
    private OrbitCamera _orbit = new(-2.3f, 0.35f, 10, Vector3.Zero);
    private FlyCamera _fly = new(new Vector3(0, -10, 2), MathF.PI / 2, 0);
    private Vector3 _movement;
    private float _boost = 1;
    private int _version;

    public CameraMode Mode
    {
        get
        {
            lock (_gate)
            {
                return field;
            }
        }

        private set;
    }

    /// <summary>Changes whenever the camera moves, so a view knows to draw again.</summary>
    public int Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>True while keys are held to fly: the view keeps drawing frames.</summary>
    public bool IsMoving
    {
        get
        {
            lock (_gate)
            {
                return Mode == CameraMode.Fly && _movement != Vector3.Zero;
            }
        }
    }

    public OrbitCamera Orbit
    {
        get
        {
            lock (_gate)
            {
                return _orbit;
            }
        }
    }

    public FlyCamera Fly
    {
        get
        {
            lock (_gate)
            {
                return _fly;
            }
        }
    }

    /// <summary>Looks at the whole of <paramref name="bounds"/> from the default three-quarter angle, in orbit mode.</summary>
    public void Frame(BoundingSphere bounds, float yaw = -2.3f, float pitch = 0.35f)
    {
        float radius = Math.Max(bounds.Radius, 1e-3f);
        Set(() =>
        {
            _orbit = new OrbitCamera(yaw, pitch, radius / MathF.Sin(0.4f) * 1.05f, bounds.Center, _orbit.FieldOfView);
            _fly = FlyCamera.FromOrbit(_orbit);
            _movement = Vector3.Zero;
            Mode = CameraMode.Orbit;
        });
    }

    /// <summary>Puts the fly camera somewhere, and switches to flying.</summary>
    public void PlaceFly(FlyCamera camera) => Set(() =>
    {
        _fly = camera;
        Mode = CameraMode.Fly;
    });

    /// <summary>Sets the flying speed (metres per second), within the camera's limits.</summary>
    public void SetFlySpeed(float speed) => Set(() => _fly = _fly with { Speed = Math.Clamp(speed, FlyCamera.MinSpeed, FlyCamera.MaxSpeed) });

    public void SetOrbit(OrbitCamera camera) => Set(() =>
    {
        _orbit = camera;
        _fly = FlyCamera.FromOrbit(camera) with { Speed = _fly.Speed };
        Mode = CameraMode.Orbit;
    });

    /// <summary>
    /// Mouse drag in pixels: orbits in orbit mode, turns the view when flying.
    /// </summary>
    public void Drag(float dx, float dy) => Set(() =>
    {
        if (Mode == CameraMode.Orbit)
        {
            _orbit = _orbit.Orbit(-dx * 0.01f, dy * 0.01f);
        }
        else
        {
            _fly = _fly.Look(-dx * 0.005f, -dy * 0.005f);
        }
    });

    /// <summary>Pans by fractions of the view height (orbit), or slides sideways and up (fly).</summary>
    public void Pan(float right, float up) => Set(() =>
    {
        if (Mode == CameraMode.Orbit)
        {
            _orbit = _orbit.Pan(right, up);
        }
        else
        {
            float scale = _fly.Speed * 0.5f;
            _fly = _fly with { Position = _fly.Position - (_fly.Right * right * scale) + (Vector3.UnitZ * up * scale) };
        }
    });

    /// <summary>Wheel steps: zoom in orbit mode, speed when flying.</summary>
    public void Wheel(float steps) => Set(() =>
    {
        if (Mode == CameraMode.Orbit)
        {
            _orbit = _orbit.Zoom(MathF.Pow(0.87f, steps));
        }
        else
        {
            _fly = _fly.ChangeSpeed(steps);
        }
    });

    /// <summary>
    /// Held movement keys as (right, forward, up), each −1…1. Any movement switches to flying,
    /// starting from where the orbit camera is.
    /// </summary>
    public void SetMovement(Vector3 movement, bool boost) => Set(() =>
    {
        if (movement != Vector3.Zero && Mode == CameraMode.Orbit)
        {
            _fly = FlyCamera.FromOrbit(_orbit) with { Speed = Math.Clamp(_orbit.Distance * 0.75f, FlyCamera.MinSpeed, FlyCamera.MaxSpeed) };
            Mode = CameraMode.Fly;
        }

        _movement = movement;
        _boost = boost ? 4 : 1;
    });

    /// <summary>Advances flight by <paramref name="seconds"/>; true if the camera moved.</summary>
    public bool Update(float seconds)
    {
        lock (_gate)
        {
            if (Mode != CameraMode.Fly || _movement == Vector3.Zero || seconds <= 0)
            {
                return false;
            }

            // Long stalls (a window drag, a breakpoint) must not fling the camera away.
            _fly = _fly.Move(_movement, Math.Min(seconds, 0.1f), _boost);
            _version++;
            return true;
        }
    }

    public CameraView View(float aspect)
    {
        lock (_gate)
        {
            return Mode == CameraMode.Orbit ? CameraView.FromOrbit(_orbit, aspect) : CameraView.FromFly(_fly, aspect);
        }
    }

    private void Set(Action change)
    {
        lock (_gate)
        {
            change();
            _version++;
        }
    }
}
