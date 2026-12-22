using System.Numerics;
using System.Text.RegularExpressions;
using Angel9.Formats.Models;

namespace Angel9.Formats.Characters;

/// <summary>What a hinge opens.</summary>
public enum HingeKind
{
    /// <summary>A door hinged on a vertical edge.</summary>
    Door,

    /// <summary>The bonnet, hinged on its rear edge.</summary>
    Bonnet,

    /// <summary>The boot, hinged on its top edge.</summary>
    Boot,
}

/// <summary>A part of a vehicle that opens about its bone.</summary>
/// <param name="Bone">The bone it turns about (its origin is the hinge).</param>
/// <param name="Axis">The hinge axis in the bone's own space, signed so that a positive angle opens it.</param>
/// <param name="MaxAngle">How far it opens, in radians.</param>
public sealed record Hinge(int Bone, string Name, HingeKind Kind, Vector3 Axis, float MaxAngle);

/// <summary>A wheel of a vehicle: the bone it turns on and its size.</summary>
/// <param name="Left">On the vehicle's left (negative X), where the rim library's wheels face as modelled.</param>
/// <param name="Radius">The tyre's outer radius in metres.</param>
public sealed record WheelSlot(int Bone, string Name, bool Left, float Radius);

/// <summary>
/// A vehicle's moving parts, found from its skeleton's bone names (checked on the full install's
/// vehicles, 2026-11-27): doors, the bonnet and the boot on their bones, and the wheels, which the
/// vehicle does not carry: they come from a shared library of rims and tyres placed on its wheel bones.
/// </summary>
public static partial class VehicleRig
{
    /// <summary>The tyre's outer radius where nothing better is known, in metres.</summary>
    public const float DefaultRadius = 0.36f;

    private const float DoorAngle = 70 * MathF.PI / 180;
    private const float BonnetAngle = 50 * MathF.PI / 180;
    private const float BootAngle = 60 * MathF.PI / 180;

    /// <summary>True if the skeleton is a vehicle's: it has wheel bones.</summary>
    public static bool IsVehicle(Skeleton skeleton) => skeleton.Bones.Any(b => b.Name is { } n && WheelBone().IsMatch(n));

    /// <summary>The wheel bones: wheel_lf, wheel_rr, wheel_lm1…, and a bike's wheel_f and wheel_r.</summary>
    public static IReadOnlyList<int> WheelBones(Skeleton skeleton) =>
        [.. skeleton.Bones.Where(b => b.Name is { } n && WheelBone().IsMatch(n)).Select(b => b.Index)];

    /// <summary>
    /// The wheels to place: each wheel bone with a radius measured from <paramref name="shell"/>
    /// (the vehicle's low-detail fragment, which keeps its wheels in its own mesh): how far the
    /// lowest vertex near the wheel lies below its bone. <see cref="DefaultRadius"/> without one.
    /// </summary>
    public static IReadOnlyList<WheelSlot> Wheels(Skeleton skeleton, Model? shell)
    {
        var wheels = new List<WheelSlot>();
        foreach (int bone in WheelBones(skeleton))
        {
            Vector3 at = skeleton.BindMatrices[bone].Translation;
            float radius = shell is null ? DefaultRadius : MeasureRadius(shell, at);
            wheels.Add(new WheelSlot(bone, skeleton.Bones[bone].DisplayName, at.X < 0, radius));
        }

        return wheels;
    }

    /// <summary>How far below <paramref name="hub"/> the model reaches within the wheel's footprint; <see cref="DefaultRadius"/> if nothing is there.</summary>
    public static float MeasureRadius(Model shell, Vector3 hub)
    {
        float lowest = float.MaxValue;
        foreach (ModelMesh mesh in shell.Meshes)
        {
            foreach (Vector3 p in mesh.Positions)
            {
                if (MathF.Abs(p.X - hub.X) < 0.35f && MathF.Abs(p.Y - hub.Y) < 0.9f && p.Z < lowest)
                {
                    lowest = p.Z;
                }
            }
        }

        float radius = hub.Z - lowest;
        return radius is > 0.1f and < 2.5f ? radius : DefaultRadius;
    }

    /// <summary>
    /// Where a library wheel goes: scaled so the tyre's outer radius (<paramref name="modelRadius"/>
    /// as modelled) matches the slot's, turned to face out on the right side, and moved onto the
    /// wheel bone at rest (row vectors).
    /// </summary>
    public static Matrix4x4 Placement(Skeleton skeleton, WheelSlot wheel, float modelRadius)
    {
        float scale = wheel.Radius / Math.Max(0.05f, modelRadius);
        Matrix4x4 turn = wheel.Left ? Matrix4x4.Identity : Matrix4x4.CreateRotationZ(MathF.PI);
        return Matrix4x4.CreateScale(scale) * turn * skeleton.BindMatrices[wheel.Bone];
    }

    /// <summary>A library wheel's outer radius as modelled: the largest distance from its axle (the X axis).</summary>
    public static float ModelRadius(Model wheel)
    {
        float radius = 0;
        foreach (ModelMesh mesh in wheel.Meshes)
        {
            foreach (Vector3 p in mesh.Positions)
            {
                radius = MathF.Max(radius, MathF.Sqrt((p.Y * p.Y) + (p.Z * p.Z)));
            }
        }

        return radius;
    }

    /// <summary>
    /// The doors, bonnet and boot of a vehicle that geometry follows, each with the way it opens:
    /// doors turn about the vertical, outwards (away from the vehicle's middle); the bonnet and
    /// boot about the vehicle's width, upwards.
    /// </summary>
    public static IReadOnlyList<Hinge> Hinges(Model vehicle)
    {
        if (vehicle.Skeleton is not { } skeleton)
        {
            return [];
        }

        Vector3 middle = vehicle.Center;
        var hinges = new List<Hinge>();
        foreach (SkeletonBone bone in skeleton.Bones)
        {
            if (bone.Name is not { } name || KindOf(name) is not { } kind)
            {
                continue;
            }

            // Where the part's geometry is: the vertices that follow the bone or a bone under it.
            Vector3? centre = Centroid(vehicle, skeleton, bone.Index);
            if (centre is not { } c)
            {
                continue;
            }

            Matrix4x4 rest = skeleton.BindMatrices[bone.Index];
            Vector3 hinge = rest.Translation;
            Vector3 axis = kind == HingeKind.Door ? Vector3.UnitZ : Vector3.UnitX;
            float angle = kind switch
            {
                HingeKind.Door => DoorAngle,
                HingeKind.Bonnet => BonnetAngle,
                _ => BootAngle,
            };

            // Of the two ways to turn, the one that takes the part outwards (doors) or up.
            Vector3 opened = hinge + Vector3.Transform(c - hinge, Quaternion.CreateFromAxisAngle(axis, angle / 2));
            bool forward = kind == HingeKind.Door
                ? Flat(opened - middle).Length() >= Flat(c - middle).Length()
                : opened.Z >= c.Z;
            Vector3 signed = forward ? axis : -axis;

            // The axis in the bone's own space, where its pose turns.
            Matrix4x4.Invert(rest, out Matrix4x4 toBone);
            Vector3 local = Vector3.Normalize(Vector3.TransformNormal(signed, toBone));
            hinges.Add(new Hinge(bone.Index, name, kind, local, angle));
        }

        return hinges;
    }

    /// <summary>Turns each hinge's bone open by <paramref name="amount"/> (0 shut, 1 fully open), over the pose given.</summary>
    public static void Open(IReadOnlyList<Hinge> hinges, float amount, Span<BonePose> pose)
    {
        if (amount <= 0)
        {
            return;
        }

        foreach (Hinge hinge in hinges)
        {
            if (hinge.Bone < pose.Length)
            {
                Quaternion turn = Quaternion.CreateFromAxisAngle(hinge.Axis, hinge.MaxAngle * Math.Clamp(amount, 0, 1));
                pose[hinge.Bone].Rotation = Quaternion.Normalize(Quaternion.Concatenate(turn, pose[hinge.Bone].Rotation));
            }
        }
    }

    /// <summary>
    /// A rim and tyre to start with, by what the vehicle is: a bicycle's for a small two-wheeler, a
    /// motorbike's for a larger one, a truck's for six wheels or more, the emergency services'
    /// for their vehicles, otherwise plain steel. The game's own choice is in data Angel9 does not decode.
    /// </summary>
    public static (string Rim, string Tyre) DefaultWheels(string vehicle, IReadOnlyList<WheelSlot> wheels)
    {
        string name = vehicle.ToLowerInvariant();
        if (wheels.Count <= 2)
        {
            bool bicycle = name.Contains("bmx", StringComparison.Ordinal) || name.Contains("bicycle", StringComparison.Ordinal)
                || name.Contains("cruiser", StringComparison.Ordinal) || wheels.All(w => w.Radius < 0.36f);
            return bicycle ? ("rim_motorbike_bicycle_001", "tyre_bicycle_bmx_001") : ("rim_motorbike_street_001", "tyre_motorbike_001");
        }

        if (wheels.Count >= 6)
        {
            return ("rim_truck_001", "tyre_truck_001");
        }

        return name.Contains("ambulance", StringComparison.Ordinal) || name.Contains("police", StringComparison.Ordinal)
            || name.Contains("sheriff", StringComparison.Ordinal) || name.Contains("fire", StringComparison.Ordinal)
            ? ("rim_serv911_01", "tyre_car_001")
            : ("rim_uni_steel_001", "tyre_car_001");
    }

    /// <summary>The name of a vehicle's fragment at a level of detail: "ambulance_hi", "ambulance_mid", "ambulance".</summary>
    public static string AtDetail(string name, PartDetail detail)
    {
        string bare = BaseName(name);
        return detail switch
        {
            PartDetail.High => bare + "_hi",
            PartDetail.Medium => bare + "_mid",
            _ => bare,
        };
    }

    /// <summary>A fragment's name without its "_hi" or "_mid".</summary>
    public static string BaseName(string name) =>
        name.EndsWith("_hi", StringComparison.OrdinalIgnoreCase) ? name[..^3]
        : name.EndsWith("_mid", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name;

    /// <summary>The detail a fragment's name says.</summary>
    public static PartDetail DetailOf(string name) =>
        name.EndsWith("_hi", StringComparison.OrdinalIgnoreCase) ? PartDetail.High
        : name.EndsWith("_mid", StringComparison.OrdinalIgnoreCase) ? PartDetail.Medium
        : PartDetail.Low;

    private static HingeKind? KindOf(string name) =>
        name is "bonnet" ? HingeKind.Bonnet
        : name is "boot" ? HingeKind.Boot
        : DoorBone().IsMatch(name) ? HingeKind.Door
        : null;

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);

    private static Vector3? Centroid(Model vehicle, Skeleton skeleton, int bone)
    {
        // Bones at or under the hinge's bone (parents come first, so one pass marks them).
        var under = new bool[skeleton.Count];
        under[bone] = true;
        for (int i = bone + 1; i < skeleton.Count; i++)
        {
            int parent = skeleton.Bones[i].Parent;
            under[i] = parent >= 0 && under[parent];
        }

        Vector3 sum = Vector3.Zero;
        float total = 0;
        foreach (ModelMesh mesh in vehicle.Meshes)
        {
            if (mesh.Skin is not { } skin)
            {
                continue;
            }

            int[] map = skin.Bind(skeleton);
            for (int v = 0; v < skin.VertexCount; v++)
            {
                for (int k = 0; k < skin.Influences; k++)
                {
                    int joint = skin.Joints[(v * skin.Influences) + k];
                    byte weight = skin.Weights[(v * skin.Influences) + k];
                    if (weight > 0 && joint < map.Length && map[joint] >= 0 && under[map[joint]])
                    {
                        sum += mesh.Positions[v] * weight;
                        total += weight;
                    }
                }
            }
        }

        return total > 0 ? sum / total : null;
    }

    [GeneratedRegex("^wheel_(?:[lr][fmr][0-9]*|[fr])$", RegexOptions.CultureInvariant)]
    private static partial Regex WheelBone();

    // door_dside_f, door_pside_r, door_dside_m1, door_extra_3; not the droop, card, handle or lock bones.
    [GeneratedRegex("^door_(?:[dp]side_[a-z][0-9]*|extra_[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DoorBone();
}
