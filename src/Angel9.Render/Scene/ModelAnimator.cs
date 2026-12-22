using System.Numerics;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

/// <summary>
/// What a model view plays: a clip, where in it, how fast, and whether its bones show. The UI
/// sets it from its thread; the render thread advances it each frame. Thread-safe.
/// </summary>
public sealed class AnimationPlayer
{
    private readonly Lock _gate = new();
    private ClipPose? _clip;
    private double _time;
    private bool _playing;
    private float _speed = 1;
    private bool _loop = true;
    private bool _showBones;
    private int _selectedBone = -1;
    private PoseEditor? _editor;
    private bool _rootMotion;
    private int _version;

    /// <summary>Something changed that needs a frame (raised on the thread that changed it).</summary>
    public event Action? Changed;

    /// <summary>The time moved by playing, or playing stopped at the end (raised on the render thread).</summary>
    public event Action<double, bool>? Advanced;

    public ClipPose? Clip
    {
        get
        {
            lock (_gate)
            {
                return _clip;
            }
        }

        set
        {
            Update(() =>
            {
                _clip = value;
                _time = 0;
            });
        }
    }

    /// <summary>Seconds into the clip.</summary>
    public double Time
    {
        get
        {
            lock (_gate)
            {
                return _time;
            }
        }

        set => Update(() => _time = Math.Clamp(value, 0, _clip?.Duration ?? 0));
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
            {
                return _playing;
            }
        }

        set => Update(() =>
        {
            // Play from the start again once a clip that does not loop has ended.
            if (value && !_playing && !_loop && _clip is { } clip && _time >= clip.Duration)
            {
                _time = 0;
            }

            _playing = value;
        });
    }

    /// <summary>1 plays as stored; 0.5 at half speed.</summary>
    public float Speed
    {
        get
        {
            lock (_gate)
            {
                return _speed;
            }
        }

        set => Update(() => _speed = Math.Clamp(value, 0.01f, 10f));
    }

    public bool Loop
    {
        get
        {
            lock (_gate)
            {
                return _loop;
            }
        }

        set => Update(() => _loop = value);
    }

    public bool ShowBones
    {
        get
        {
            lock (_gate)
            {
                return _showBones;
            }
        }

        set => Update(() => _showBones = value);
    }

    /// <summary>A bone to highlight in the overlay, or -1.</summary>
    public int SelectedBone
    {
        get
        {
            lock (_gate)
            {
                return _selectedBone;
            }
        }

        set => Update(() => _selectedBone = value);
    }

    /// <summary>
    /// Changes the pose after the clip (or the rest pose) is applied, such as opening a vehicle's
    /// doors; null for none. Set a new one to redraw.
    /// </summary>
    public PoseEditor? Editor
    {
        get
        {
            lock (_gate)
            {
                return _editor;
            }
        }

        set => Update(() => _editor = value);
    }

    /// <summary>Moves the model along with a clip's mover (root motion) instead of playing it in place.</summary>
    public bool RootMotion
    {
        get
        {
            lock (_gate)
            {
                return _rootMotion;
            }
        }

        set => Update(() => _rootMotion = value);
    }

    /// <summary>The state to draw after <paramref name="seconds"/> more of playing.</summary>
    public PlayerState Advance(double seconds)
    {
        bool moved, ended = false;
        PlayerState state;
        lock (_gate)
        {
            moved = _playing && _clip is not null && seconds > 0;
            if (moved)
            {
                double duration = Math.Max(_clip!.Duration, 1e-3);
                _time += Math.Min(seconds, 0.25) * _speed; // a long stall does not skip ahead
                if (_time >= duration)
                {
                    if (_loop)
                    {
                        _time %= duration;
                    }
                    else
                    {
                        _time = duration;
                        _playing = false;
                        ended = true;
                    }
                }

                _version++;
            }

            state = new PlayerState(_version, _clip, (float)_time, _showBones, _selectedBone, _playing, _editor, _rootMotion);
        }

        if (moved)
        {
            Advanced?.Invoke(state.Time, ended);
        }

        return state;
    }

    private void Update(Action change)
    {
        lock (_gate)
        {
            change();
            _version++;
        }

        Changed?.Invoke();
    }
}

/// <summary>A copy of a player's state for one frame.</summary>
public readonly record struct PlayerState(int Version, ClipPose? Clip, float Time, bool ShowBones, int SelectedBone, bool Playing, PoseEditor? Editor = null, bool RootMotion = false);

/// <summary>Changes a pose (relative to each bone's parent) of <paramref name="skeleton"/> in place.</summary>
public delegate void PoseEditor(Skeleton skeleton, Span<BonePose> pose);

/// <summary>
/// Poses one model of a scene each frame from an <see cref="AnimationPlayer"/>: samples the clip
/// (or the rest pose), skins the mesh on the CPU into the scene, and draws the bones as overlay
/// lines when asked. Call <see cref="OnFrame"/> from the render thread.
/// </summary>
public sealed class ModelAnimator
{
    private readonly RenderScene _scene;
    private readonly int _archetype;
    private readonly Skeleton _skeleton;
    private readonly MeshSkinner? _skinner;
    private readonly AnimationPlayer _player;
    private readonly float _jointSize;
    private readonly BonePose[] _pose;
    private readonly Matrix4x4[] _global;
    private readonly Matrix4x4[] _skin;
    private readonly MeshVertex[]? _vertices;
    private int _drawnVersion = -1;
    private bool _linesShown;

    public ModelAnimator(RenderScene scene, int archetype, Model model, MeshData mesh, AnimationPlayer player)
    {
        _scene = scene;
        _archetype = archetype;
        _skeleton = model.Skeleton ?? throw new ArgumentException("The model has no skeleton.", nameof(model));
        _skinner = MeshSkinner.Create(model, mesh);
        _player = player;
        _jointSize = model.Radius * 0.006f;
        _pose = new BonePose[_skeleton.Count];
        _global = new Matrix4x4[_skeleton.Count];
        _skin = new Matrix4x4[_skeleton.Count];
        _vertices = _skinner is null ? null : new MeshVertex[_skinner.VertexCount];
    }

    public Skeleton Skeleton => _skeleton;

    /// <summary>True if the mesh follows the skeleton (otherwise only the bones can move).</summary>
    public bool Skins => _skinner is not null;

    /// <summary>Palette entries no bone matched (see <see cref="MeshSkinner.Unbound"/>).</summary>
    public int Unbound => _skinner?.Unbound ?? 0;

    /// <summary>Poses the model for this frame if anything changed; returns true if it did.</summary>
    public bool OnFrame(double seconds)
    {
        PlayerState state = _player.Advance(seconds);
        if (state.Version == _drawnVersion)
        {
            return false;
        }

        _drawnVersion = state.Version;
        BonePose[] rest = _skeleton.RestPose();
        rest.CopyTo(_pose, 0);
        ClipPose? playing = state.Clip is { } clip && ReferenceEquals(clip.Skeleton, _skeleton) ? clip : null;
        playing?.Sample(state.Time, _pose);
        state.Editor?.Invoke(_skeleton, _pose);
        _skeleton.GlobalTransforms(_pose, _global);

        // Root motion: the mover's way from where the clip starts, applied to the whole model.
        if (state.RootMotion && playing is { HasRootMotion: true })
        {
            Matrix4x4 moved = playing.RootMotionSinceStart(state.Time);
            for (int i = 0; i < _global.Length; i++)
            {
                _global[i] *= moved;
            }
        }
        if (_skinner is not null)
        {
            _skeleton.SkinMatrices(_global, _skin);
            _skinner.Apply(_skin, _vertices!);
            _scene.UpdateVertices(_archetype, _vertices!);
        }

        if (state.ShowBones)
        {
            _scene.Lines = SkeletonLines.Build(_skeleton, _global, state.SelectedBone, _jointSize);
            _linesShown = true;
        }
        else if (_linesShown)
        {
            _scene.Lines = [];
            _linesShown = false;
        }

        return true;
    }
}
