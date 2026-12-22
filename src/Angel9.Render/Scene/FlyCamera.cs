using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

/// <summary>
/// A free-flying camera in the game's Z-up space: WASD moves along the view, Q and E down and
/// up, the mouse turns it. Speed is in world units (metres) per second.
/// </summary>
/// <param name="Yaw">Angle around Z, in radians; 0 looks along +X.</param>
/// <param name="Pitch">Angle above the horizon, in radians.</param>
public sealed record FlyCamera(Vector3 Position, float Yaw, float Pitch, float Speed = 10, float FieldOfView = 0.8f, float Near = 0.05f)
{
    public const float MinSpeed = 0.05f;
    public const float MaxSpeed = 5000;

    public Vector3 Forward => new(MathF.Cos(Pitch) * MathF.Cos(Yaw), MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch));

    public Vector3 Right => Vector3.Normalize(new Vector3(MathF.Sin(Yaw), -MathF.Cos(Yaw), 0));

    /// <summary>A fly camera at an orbit camera's eye, looking at its target.</summary>
    public static FlyCamera FromOrbit(OrbitCamera orbit)
    {
        Vector3 eye = orbit.Eye;
        Vector3 direction = Vector3.Normalize(orbit.Target - eye);
        float speed = Math.Clamp(orbit.Distance, MinSpeed, MaxSpeed);
        return new FlyCamera(eye, MathF.Atan2(direction.Y, direction.X), MathF.Asin(Math.Clamp(direction.Z, -1, 1)), speed, orbit.FieldOfView, Math.Max(orbit.Distance * 1e-3f, 1e-4f));
    }

    /// <summary>An orbit camera around the point <paramref name="distance"/> ahead.</summary>
    public OrbitCamera ToOrbit(float distance)
    {
        Vector3 target = Position + (Forward * distance);
        // OrbitCamera's eye is target + distance * (cos p cos y, cos p sin y, sin p): the opposite direction.
        return new OrbitCamera(Yaw + MathF.PI, -Pitch, distance, target, FieldOfView);
    }

    /// <summary>Turns by mouse movement in radians.</summary>
    public FlyCamera Look(float yaw, float pitch) =>
        this with { Yaw = Yaw + yaw, Pitch = Math.Clamp(Pitch + pitch, -1.55f, 1.55f) };

    /// <summary>
    /// Moves for <paramref name="seconds"/>: <paramref name="input"/> is (right, forward, up),
    /// each −1…1; <paramref name="boost"/> multiplies the speed (Shift).
    /// </summary>
    public FlyCamera Move(Vector3 input, float seconds, float boost = 1)
    {
        if (input == Vector3.Zero || seconds <= 0)
        {
            return this;
        }

        Vector3 direction = (Right * input.X) + (Forward * input.Y) + (Vector3.UnitZ * input.Z);
        if (direction.LengthSquared() > 1)
        {
            direction = Vector3.Normalize(direction);
        }

        return this with { Position = Position + (direction * Speed * boost * seconds) };
    }

    /// <summary>Wheel steps change the speed by about 20% each.</summary>
    public FlyCamera ChangeSpeed(float steps) => this with { Speed = Math.Clamp(Speed * MathF.Pow(1.2f, steps), MinSpeed, MaxSpeed) };
}
