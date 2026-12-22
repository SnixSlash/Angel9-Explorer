using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

/// <summary>
/// What one frame sees: view and projection in System.Numerics' row-vector convention
/// (<c>clip = position * ViewProjection</c>), uploaded as they are, which WGSL reads as the
/// column-major transpose, so <c>view_proj * vec4(p, 1)</c> in a shader gives the same result.
/// The projection is reversed-Z with an infinite far plane: depth 1 at the near plane, falling
/// towards 0 far away, which keeps precision over a whole map.
/// </summary>
public readonly record struct CameraView(Matrix4x4 View, Matrix4x4 Projection, Vector3 Eye, Vector3 Forward, float FieldOfView, float Aspect, float Near)
{
    public Matrix4x4 ViewProjection => View * Projection;

    /// <summary>Pixels per world unit at distance 1, for a viewport of <paramref name="heightPixels"/>.</summary>
    public float PixelsPerUnitAtOne(int heightPixels) => heightPixels / (2 * MathF.Tan(FieldOfView / 2));

    public static CameraView LookAt(Vector3 eye, Vector3 target, float fieldOfView, float aspect, float near)
    {
        Vector3 forward = target - eye;
        forward = forward.LengthSquared() < 1e-20f ? Vector3.UnitY : Vector3.Normalize(forward);
        Vector3 up = MathF.Abs(Vector3.Dot(forward, Vector3.UnitZ)) > 0.999f ? Vector3.UnitY : Vector3.UnitZ;
        Matrix4x4 view = Matrix4x4.CreateLookAt(eye, eye + forward, up);
        return new CameraView(view, ReversedInfinitePerspective(fieldOfView, aspect, near), eye, forward, fieldOfView, aspect, near);
    }

    /// <summary>The view an orbit camera gives, with a near plane scaled to its distance.</summary>
    public static CameraView FromOrbit(OrbitCamera camera, float aspect) =>
        LookAt(camera.Eye, camera.Target, camera.FieldOfView, aspect, Math.Max(camera.Distance * 1e-3f, 1e-4f));

    public static CameraView FromFly(FlyCamera camera, float aspect) =>
        LookAt(camera.Position, camera.Position + camera.Forward, camera.FieldOfView, aspect, camera.Near);

    /// <summary>
    /// Right-handed perspective projection with reversed depth and no far plane: a point at
    /// view-space z = -near lands on depth 1, and depth tends to 0 as z goes to minus infinity.
    /// </summary>
    public static Matrix4x4 ReversedInfinitePerspective(float fieldOfView, float aspect, float near)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(near, 0);
        float yScale = 1 / MathF.Tan(fieldOfView / 2);
        float xScale = yScale / Math.Max(aspect, 1e-6f);
        return new Matrix4x4(
            xScale, 0, 0, 0,
            0, yScale, 0, 0,
            0, 0, 0, -1,
            0, 0, near, 0);
    }
}
