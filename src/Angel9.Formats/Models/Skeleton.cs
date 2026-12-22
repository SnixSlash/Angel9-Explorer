// Skeleton layout: the bone record's name and parent fields as vice-lens (MIT) reads them, the
// rest worked out and checked on the game's files here (see docs/format-notes.md, Skeletons).

using System.Numerics;
using Angel9.Core.Hashing;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Models;

/// <summary>One bone: its place in the hierarchy and its rest pose relative to its parent.</summary>
/// <param name="Index">Its position in the skeleton.</param>
/// <param name="Name">As stored, for example "SKEL_Spine3"; null if the name could not be read.</param>
/// <param name="Hash">joaat of the lower-case name: what animations and bone palettes call the bone.</param>
/// <param name="Tag">A 16-bit id the skeleton also keeps (GTA V's bone tag); 0 for the root.</param>
/// <param name="Parent">The parent bone's index, or -1 for a root.</param>
/// <param name="Rotation">Rest rotation relative to the parent.</param>
/// <param name="Translation">Rest position relative to the parent.</param>
/// <param name="Scale">Rest scale (1, 1, 1 in every bone seen).</param>
public sealed record SkeletonBone(int Index, string? Name, uint Hash, ushort Tag, int Parent, Quaternion Rotation, Vector3 Translation, Vector3 Scale)
{
    /// <summary>The name, or the hash where there is none.</summary>
    public string DisplayName => Name ?? $"0x{Hash:X8}";

    /// <summary>The rest pose as a matrix relative to the parent (row vectors: p' = p · M).</summary>
    public Matrix4x4 LocalMatrix => Skeleton.Compose(Scale, Rotation, Translation);
}

/// <summary>A pose for every bone of a skeleton, relative to each bone's parent.</summary>
public struct BonePose(Quaternion rotation, Vector3 translation, Vector3 scale)
{
    public Quaternion Rotation = rotation;

    public Vector3 Translation = translation;

    public Vector3 Scale = scale;
}

/// <summary>
/// A drawable's skeleton (crSkeletonData): bones with names, parents and rest poses, and the
/// inverse bind matrices that take model space into each bone's space.
/// </summary>
/// <remarks>
/// <para>
/// Skeleton: +0x10 u32 1, +0x18 u32 bucket count and +0x1C entry count of the bone id map at
/// +0x20 (16-byte entries: u32 key, u32 0, u32 bone index…; keys are names' joaat hashes and
/// 16-bit tags), +0x28 bones (0x50 bytes each), +0x30 inverse bind matrices (4×4 floats, rows,
/// translation in the last row), +0x38 rest matrices relative to the parent (the last column is
/// not zero; not read), +0x40 u16 parent indices, +0x48 a block of the names, +0x60/+0x64/+0x68
/// three hashes, +0x6C and +0x6E the bone count twice.
/// </para>
/// <para>
/// Bone: +0x00 rotation (x, y, z, w), +0x10 translation and at +0x1C the name's joaat hash, +0x20
/// scale, +0x30 name pointer, +0x40 u16 flags, +0x44 u16 next sibling (0xFFFF: none), +0x46 u16
/// parent (0xFFFF: none), +0x48 u16 index, +0x4A u16 tag, +0x4C u16 index again, +0x4E u16 the
/// index after its last descendant.
/// </para>
/// </remarks>
public sealed class Skeleton
{
    public const int BoneBytes = 0x50;
    public const int MaxBones = 4096;

    private readonly Dictionary<uint, int> _byHash;

    public Skeleton(IReadOnlyList<SkeletonBone> bones, IReadOnlyList<Matrix4x4>? inverseBind = null, uint signature = 0)
    {
        Bones = bones;
        Signature = signature;
        _byHash = new Dictionary<uint, int>(bones.Count);
        foreach (SkeletonBone bone in bones)
        {
            _byHash.TryAdd(bone.Hash, bone.Index);
        }

        Matrix4x4[] rest = GlobalTransforms(RestPose());
        BindMatrices = rest;
        if (inverseBind is { } stored && stored.Count == bones.Count)
        {
            InverseBindMatrices = [.. stored];
        }
        else
        {
            InverseBindMatrices = [.. rest.Select(m => Matrix4x4.Invert(m, out Matrix4x4 inverse) ? inverse : Matrix4x4.Identity)];
        }
    }

    public IReadOnlyList<SkeletonBone> Bones { get; }

    /// <summary>Each bone's rest pose in model space, worked out from the bones' local poses.</summary>
    public Matrix4x4[] BindMatrices { get; }

    /// <summary>Model space to each bone's space at rest, as stored.</summary>
    public Matrix4x4[] InverseBindMatrices { get; }

    /// <summary>The first of the three hashes the skeleton keeps (+0x60).</summary>
    public uint Signature { get; }

    public int Count => Bones.Count;

    /// <summary>The bone with this name hash, or -1.</summary>
    public int IndexOf(uint hash) => _byHash.TryGetValue(hash, out int index) ? index : -1;

    public int IndexOf(string name) => IndexOf(Joaat.HashName(name));

    public bool Contains(uint hash) => _byHash.ContainsKey(hash);

    /// <summary>Every bone at rest.</summary>
    public BonePose[] RestPose()
    {
        var pose = new BonePose[Bones.Count];
        for (int i = 0; i < pose.Length; i++)
        {
            SkeletonBone bone = Bones[i];
            pose[i] = new BonePose(bone.Rotation, bone.Translation, bone.Scale);
        }

        return pose;
    }

    /// <summary>Each bone's transform in model space for a pose given relative to the parents.</summary>
    public Matrix4x4[] GlobalTransforms(ReadOnlySpan<BonePose> pose)
    {
        var global = new Matrix4x4[Bones.Count];
        GlobalTransforms(pose, global);
        return global;
    }

    /// <inheritdoc cref="GlobalTransforms(ReadOnlySpan{BonePose})"/>
    public void GlobalTransforms(ReadOnlySpan<BonePose> pose, Span<Matrix4x4> global)
    {
        for (int i = 0; i < Bones.Count; i++)
        {
            BonePose p = i < pose.Length ? pose[i] : new BonePose(Bones[i].Rotation, Bones[i].Translation, Bones[i].Scale);
            Matrix4x4 local = Compose(p.Scale, p.Rotation, p.Translation);
            int parent = Bones[i].Parent;
            // Parents come before their children in every skeleton seen; a parent stored later
            // (never seen) is treated as the root rather than read before it is worked out.
            global[i] = parent >= 0 && parent < i ? local * global[parent] : local;
        }
    }

    /// <summary>What skinning multiplies each bone's vertices by: model space at rest to model space posed.</summary>
    public void SkinMatrices(ReadOnlySpan<Matrix4x4> global, Span<Matrix4x4> skin)
    {
        for (int i = 0; i < Bones.Count; i++)
        {
            skin[i] = InverseBindMatrices[i] * global[i];
        }
    }

    /// <summary>
    /// This skeleton with the bones of <paramref name="extra"/> it lacks added after its own:
    /// clothes carry cloth bones under the body's bones. An added bone hangs from the bone of
    /// the same name as its parent in <paramref name="extra"/>, or from the first root, and keeps
    /// its rest place in model space.
    /// </summary>
    public Skeleton Merge(Skeleton extra) => Merge(extra, null);

    /// <inheritdoc cref="Merge(Skeleton)"/>
    /// <param name="anchor">
    /// For a bone of <paramref name="extra"/> whose parent this skeleton lacks (a root of a part's
    /// own rig), the bone of this skeleton to hang it under, or -1 for the first root.
    /// </param>
    public Skeleton Merge(Skeleton extra, Func<int, int>? anchor)
    {
        var bones = new List<SkeletonBone>(Bones);
        var inverse = new List<Matrix4x4>(InverseBindMatrices);
        var global = new List<Matrix4x4>(BindMatrices);
        var indexOf = new Dictionary<uint, int>(_byHash);
        foreach (SkeletonBone bone in extra.Bones)
        {
            if (indexOf.ContainsKey(bone.Hash))
            {
                continue;
            }

            int parent = bone.Parent >= 0 && indexOf.TryGetValue(extra.Bones[bone.Parent].Hash, out int p) ? p
                : anchor?.Invoke(bone.Index) is int a && a >= 0 && a < Bones.Count ? a
                : bones.Count > 0 ? 0 : -1;
            Matrix4x4 rest = extra.BindMatrices[bone.Index];
            Matrix4x4 local = parent >= 0 && Matrix4x4.Invert(global[parent], out Matrix4x4 parentInverse) ? rest * parentInverse : rest;
            if (!Matrix4x4.Decompose(local, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
            {
                (scale, rotation, translation) = (bone.Scale, bone.Rotation, bone.Translation);
            }

            int index = bones.Count;
            bones.Add(bone with { Index = index, Parent = parent, Rotation = Quaternion.Normalize(rotation), Translation = translation, Scale = scale });
            inverse.Add(extra.InverseBindMatrices[bone.Index]);
            global.Add(rest);
            indexOf[bone.Hash] = index;
        }

        return bones.Count == Bones.Count ? this : new Skeleton(bones, inverse, Signature);
    }

    /// <summary>scale, then rotate, then move (row vectors).</summary>
    public static Matrix4x4 Compose(Vector3 scale, Quaternion rotation, Vector3 translation)
    {
        Matrix4x4 m = Matrix4x4.CreateFromQuaternion(rotation);
        if (scale != Vector3.One)
        {
            m = Matrix4x4.CreateScale(scale) * m;
        }

        m.Translation = translation;
        return m;
    }

    /// <summary>Reads the skeleton a drawable points to at +0x18; null if it has none or it does not read as one.</summary>
    public static Skeleton? TryRead(ResourceData resource, int drawable)
    {
        try
        {
            ulong pointer = resource.U64(drawable + 0x18);
            return ResourceData.IsSystemPointer(pointer) ? Read(resource, resource.SystemOffset(pointer, 0x78)) : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Reads a skeleton at a system offset.</summary>
    /// <exception cref="InvalidDataException">It does not read as a skeleton.</exception>
    public static Skeleton Read(ResourceData r, int at)
    {
        int count = r.U16(at + 0x6C);
        if (count is < 1 or > MaxBones || r.U16(at + 0x6E) != count)
        {
            throw new InvalidDataException($"The skeleton lists {count} bones.");
        }

        int records = r.Pointer(at + 0x28, count * BoneBytes);
        Matrix4x4[]? inverse = null;
        if (ResourceData.IsSystemPointer(r.U64(at + 0x30)))
        {
            int matrices = r.Pointer(at + 0x30, count * 64);
            inverse = new Matrix4x4[count];
            for (int i = 0; i < count; i++)
            {
                inverse[i] = ReadMatrix(r, matrices + (i * 64));
            }
        }

        var bones = new SkeletonBone[count];
        for (int i = 0; i < count; i++)
        {
            int b = records + (i * BoneBytes);
            var rotation = new Quaternion(r.F32(b), r.F32(b + 4), r.F32(b + 8), r.F32(b + 12));
            var translation = new Vector3(r.F32(b + 0x10), r.F32(b + 0x14), r.F32(b + 0x18));
            var scale = new Vector3(r.F32(b + 0x20), r.F32(b + 0x24), r.F32(b + 0x28));
            if (!Finite(rotation) || !Finite(translation) || !Finite(scale))
            {
                throw new InvalidDataException($"Bone {i}'s rest pose is not a number.");
            }

            float length = rotation.Length();
            rotation = length > 1e-6f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
            string? name = null;
            ulong namePointer = r.U64(b + 0x30);
            if (ResourceData.IsSystemPointer(namePointer))
            {
                try
                {
                    name = r.CString(r.SystemOffset(namePointer), 256);
                }
                catch (InvalidDataException)
                {
                    name = null;
                }
            }

            uint hash = name is { Length: > 0 } ? Joaat.HashName(name) : r.U32(b + 0x1C);
            int parent = r.U16(b + 0x46);
            bones[i] = new SkeletonBone(i, name, hash, r.U16(b + 0x4A), parent >= count ? -1 : parent, rotation, translation, scale);
        }

        return new Skeleton(bones, inverse, r.U32(at + 0x60));
    }

    private static Matrix4x4 ReadMatrix(ResourceData r, int at)
    {
        var m = new Matrix4x4(
            r.F32(at), r.F32(at + 4), r.F32(at + 8), r.F32(at + 12),
            r.F32(at + 16), r.F32(at + 20), r.F32(at + 24), r.F32(at + 28),
            r.F32(at + 32), r.F32(at + 36), r.F32(at + 40), r.F32(at + 44),
            r.F32(at + 48), r.F32(at + 52), r.F32(at + 56), r.F32(at + 60));
        // The fourth column is padding (-0 in the inverse bind matrices seen): make it affine.
        m.M14 = m.M24 = m.M34 = 0;
        m.M44 = 1;
        return m;
    }

    private static bool Finite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
