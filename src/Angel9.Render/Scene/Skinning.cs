using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

/// <summary>
/// Moves a model's vertices with its skeleton on the CPU (linear blend skinning): each vertex
/// is the weighted sum of where its bones' skin matrices take it. Built once per model and
/// mesh; <see cref="Apply"/> then runs per frame, in parallel for big meshes.
/// </summary>
public sealed class MeshSkinner
{
    private const int ParallelVertices = 16_384;

    private readonly MeshVertex[] _rest;
    private readonly int[] _bones;
    private readonly float[] _weights;
    private readonly int _influences;

    private MeshSkinner(MeshVertex[] rest, int[] bones, float[] weights, int influences, int unbound)
    {
        _rest = rest;
        _bones = bones;
        _weights = weights;
        _influences = influences;
        Unbound = unbound;
    }

    /// <summary>Palette entries the skeleton has no bone for; they follow the nearest bone (<see cref="MeshSkin.Bind(Skeleton, ReadOnlySpan{Vector3}, out int)"/>).</summary>
    public int Unbound { get; }

    public int VertexCount => _rest.Length;

    /// <summary>
    /// The skinner for a model's mesh as <see cref="ModelMeshes.Build"/> made it, or null if the
    /// model has no skeleton or no mesh follows bones.
    /// </summary>
    public static MeshSkinner? Create(Model model, MeshData mesh)
    {
        if (model.Skeleton is not { } skeleton || !model.IsSkinned || mesh.Vertices.Length != model.VertexCount)
        {
            return null;
        }

        int influences = model.Meshes.Max(m => m.Skin?.Influences ?? 0);
        var bones = new int[mesh.Vertices.Length * influences];
        var weights = new float[mesh.Vertices.Length * influences];
        Array.Fill(bones, -1);
        int first = 0, unbound = 0;
        foreach (ModelMesh part in model.Meshes)
        {
            if (part.Skin is { } skin)
            {
                int[] map = skin.Bind(skeleton, part.Positions, out int guessed);
                unbound += guessed;
                for (int v = 0; v < part.Positions.Length; v++)
                {
                    float total = 0;
                    for (int k = 0; k < skin.Influences; k++)
                    {
                        total += skin.Weights[(v * skin.Influences) + k];
                    }

                    // A vertex with no weight at all follows its first joint, as GLB export has
                    // it: meshes on one bone (the eye caps on BM_Head) store none.
                    for (int k = 0; k < skin.Influences; k++)
                    {
                        int joint = skin.Joints[(v * skin.Influences) + k];
                        int bone = joint < map.Length ? map[joint] : -1;
                        int at = ((first + v) * influences) + k;
                        bones[at] = bone;
                        weights[at] = total > 0 ? skin.Weights[(v * skin.Influences) + k] / total : k == 0 ? 1 : 0;
                    }
                }
            }

            first += part.Positions.Length;
        }

        return new MeshSkinner(mesh.Vertices, bones, weights, influences, unbound);
    }

    /// <summary>The vertices posed by <paramref name="skin"/> (one matrix per skeleton bone), written to <paramref name="output"/>.</summary>
    public void Apply(Matrix4x4[] skin, MeshVertex[] output)
    {
        if (output.Length != _rest.Length)
        {
            throw new ArgumentException("The output must hold one vertex per mesh vertex.", nameof(output));
        }

        if (_rest.Length >= ParallelVertices)
        {
            int chunk = 4096;
            Parallel.For(0, (_rest.Length + chunk - 1) / chunk, c => ApplyRange(skin, output, c * chunk, Math.Min(_rest.Length, (c + 1) * chunk)));
        }
        else
        {
            ApplyRange(skin, output, 0, _rest.Length);
        }
    }

    private void ApplyRange(Matrix4x4[] skin, MeshVertex[] output, int start, int end)
    {
        for (int v = start; v < end; v++)
        {
            MeshVertex rest = _rest[v];
            Vector3 position = Vector3.Zero, normal = Vector3.Zero;
            float used = 0;
            for (int k = 0; k < _influences; k++)
            {
                int at = (v * _influences) + k;
                float weight = _weights[at];
                int bone = _bones[at];
                if (weight <= 0 || bone < 0 || bone >= skin.Length)
                {
                    continue;
                }

                ref readonly Matrix4x4 m = ref skin[bone];
                position += weight * Vector3.Transform(rest.Position, m);
                normal += weight * Vector3.TransformNormal(rest.Normal, m);
                used += weight;
            }

            // Weight on bones the skeleton lacks stays at rest.
            if (used < 0.999f)
            {
                position += (1 - used) * rest.Position;
                normal += (1 - used) * rest.Normal;
            }

            float length = normal.Length();
            output[v] = rest with
            {
                Position = position,
                Normal = length > 1e-12f ? normal / length : rest.Normal,
            };
        }
    }
}

/// <summary>Lines that draw a skeleton: each bone to its parent, and a small cross at each joint.</summary>
public static class SkeletonLines
{
    public const uint BoneColor = 0xFFE0C060;      // light blue (RGBA, red in the low byte)
    public const uint JointColor = 0xFFFFFFFF;
    public const uint SelectedColor = 0xFF30D8FF;  // amber
    public const uint ChildColor = 0xFF60A0FF;

    /// <param name="global">Each bone's transform in model space (posed or at rest).</param>
    /// <param name="selected">A bone to highlight with its children, or -1.</param>
    /// <param name="jointSize">Half the size of the joint crosses, in model units.</param>
    public static LineVertex[] Build(Skeleton skeleton, ReadOnlySpan<Matrix4x4> global, int selected, float jointSize)
    {
        var lines = new List<LineVertex>(skeleton.Count * 8);
        for (int i = 0; i < skeleton.Count; i++)
        {
            Vector3 at = global[i].Translation;
            int parent = skeleton.Bones[i].Parent;
            bool isSelected = i == selected;
            if (parent >= 0)
            {
                uint color = isSelected ? SelectedColor : parent == selected ? ChildColor : BoneColor;
                lines.Add(new LineVertex(global[parent].Translation, color));
                lines.Add(new LineVertex(at, color));
            }

            float size = isSelected ? jointSize * 3 : jointSize;
            uint joint = isSelected ? SelectedColor : JointColor;
            if (isSelected)
            {
                // The selected bone's own axes: X red, Y green, Z blue.
                AddAxis(lines, at, global[i], Vector3.UnitX, size * 2, 0xFF3030FF);
                AddAxis(lines, at, global[i], Vector3.UnitY, size * 2, 0xFF30FF30);
                AddAxis(lines, at, global[i], Vector3.UnitZ, size * 2, 0xFFFF6030);
            }
            else
            {
                lines.Add(new LineVertex(at - new Vector3(size, 0, 0), joint));
                lines.Add(new LineVertex(at + new Vector3(size, 0, 0), joint));
                lines.Add(new LineVertex(at - new Vector3(0, size, 0), joint));
                lines.Add(new LineVertex(at + new Vector3(0, size, 0), joint));
                lines.Add(new LineVertex(at - new Vector3(0, 0, size), joint));
                lines.Add(new LineVertex(at + new Vector3(0, 0, size), joint));
            }
        }

        return [.. lines];
    }

    private static void AddAxis(List<LineVertex> lines, Vector3 at, in Matrix4x4 m, Vector3 axis, float length, uint color)
    {
        Vector3 direction = Vector3.TransformNormal(axis, m);
        float l = direction.Length();
        lines.Add(new LineVertex(at, color));
        lines.Add(new LineVertex(at + (l > 0 ? direction / l * length : Vector3.Zero), color));
    }
}
