using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Characters;

/// <summary>A part of an assembled model: what to call it and its meshes.</summary>
public sealed record AssemblyPart(string Name, Model Model);

/// <summary>
/// Puts parts together into one model on one skeleton. The parts' meshes are kept as they are
/// (stored positions are the bind pose in the body's space, and skins name bones by hash), so
/// a part follows whatever bones of that name the skeleton has.
/// </summary>
public static class ModelAssembly
{
    /// <summary>One model holding every part's meshes and materials, on <paramref name="skeleton"/>.</summary>
    public static Model Combine(string name, IReadOnlyList<AssemblyPart> parts, Skeleton? skeleton, IReadOnlyList<string>? notes = null)
    {
        var meshes = new List<ModelMesh>();
        var materials = new List<ModelMaterial>();
        foreach (AssemblyPart part in parts)
        {
            int first = materials.Count;
            materials.AddRange(part.Model.Materials);
            foreach (ModelMesh mesh in part.Model.Meshes)
            {
                meshes.Add(new ModelMesh($"{part.Name}/{mesh.Name}", mesh.Positions, mesh.Indices, mesh.Normals, mesh.TexCoords,
                    mesh.Material >= 0 && mesh.Material < part.Model.Materials.Count ? mesh.Material + first : -1, mesh.Colors, mesh.Skin));
            }
        }

        return new Model(name, meshes, materials, notes, skeleton);
    }

    /// <summary>
    /// The body's skeleton with every bone a part carries that it lacks hung under it (cloth
    /// bones of clothes, a face rig's bones), each keeping its place at rest.
    /// </summary>
    public static Skeleton Merge(Skeleton body, IEnumerable<Model> parts)
    {
        Skeleton merged = body;
        foreach (Model part in parts)
        {
            if (part.Skeleton is { } own && !ReferenceEquals(own, body))
            {
                merged = merged.Merge(own, bone => Anchor(body, part, own, bone));
            }
        }

        return merged;
    }

    /// <summary>
    /// The body bone a root of a part's own rig hangs under: the body's deforming bone ("SKEL_…")
    /// nearest the vertices that follow the root or a bone under it (an eye rig under the head, a
    /// bracelet's under the hand), so the rig moves with the body. -1 if no vertex follows it.
    /// </summary>
    internal static int Anchor(Skeleton body, Model part, Skeleton own, int root)
    {
        var under = new bool[own.Count];
        under[root] = true;
        for (int i = root + 1; i < own.Count; i++)
        {
            int parent = own.Bones[i].Parent;
            under[i] = parent >= 0 && under[parent];
        }

        Vector3 sum = Vector3.Zero;
        float total = 0;
        foreach (ModelMesh mesh in part.Meshes)
        {
            if (mesh.Skin is not { } skin)
            {
                continue;
            }

            int[] map = skin.Bind(own);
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

        if (total <= 0)
        {
            return -1;
        }

        Vector3 middle = sum / total;
        int nearest = -1;
        float best = float.MaxValue;
        foreach (SkeletonBone bone in body.Bones)
        {
            if (bone.Name is not { } name || !name.StartsWith("SKEL_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            float distance = Vector3.DistanceSquared(body.BindMatrices[bone.Index].Translation, middle);
            if (distance < best)
            {
                (best, nearest) = (distance, bone.Index);
            }
        }

        return nearest;
    }

    /// <summary>
    /// True for a body bone that carries no skin: prop holders (PH_), orientation helpers (OH_),
    /// IK targets (IK_), the camera and the collision capsule. Clips move them as the game's
    /// systems need (a walk throws PH_L_Hand 5 m up), so a character put together here keeps
    /// them at rest under their parent: a part that falls back to one then stays on the body.
    /// </summary>
    public static bool IsHelperBone(string? name) =>
        name is not null && (name.StartsWith("PH_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("OH_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("IK_", StringComparison.OrdinalIgnoreCase) || name.Equals("Camera", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Capsule", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True if most of a part's weight is on bones under a body bone named "Watch_Root": the body
    /// keeps those at its feet, and the game moves them onto a wrist at run time.
    /// </summary>
    public static bool HangsOnWatchBones(Model part, Skeleton skeleton)
    {
        int watch = skeleton.IndexOf("Watch_Root");
        if (watch < 0)
        {
            return false;
        }

        float on = 0, total = 0;
        foreach (ModelMesh mesh in part.Meshes)
        {
            if (mesh.Skin is not { } skin)
            {
                continue;
            }

            int[] map = skin.Bind(skeleton);
            for (int i = 0; i < skin.Joints.Length; i++)
            {
                byte weight = skin.Weights[i];
                int bone = skin.Joints[i] < map.Length ? map[skin.Joints[i]] : -1;
                total += weight;
                if (bone >= 0 && Under(skeleton, bone, watch))
                {
                    on += weight;
                }
            }
        }

        return total > 0 && on > total / 2;
    }

    private static bool Under(Skeleton skeleton, int bone, int ancestor)
    {
        for (int at = bone, steps = 0; at >= 0 && steps < Skeleton.MaxBones; at = skeleton.Bones[at].Parent, steps++)
        {
            if (at == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A part dressed as a wardrobe says: its colour maps replaced by <paramref name="colour"/>
    /// (only on materials that have one: clothes' layered materials name a placeholder instead),
    /// its normal maps by <paramref name="normal"/>, and <paramref name="tint"/> (0xRRGGBB) as the
    /// colour of materials drawn without a colour map.
    /// </summary>
    public static Model Dress(Model part, TextureHit? colour, TextureHit? normal, uint? tint, TilingRules rules)
    {
        if (colour is null && normal is null && tint is null)
        {
            return part;
        }

        var materials = new List<ModelMaterial>(part.Materials.Count);
        foreach (ModelMaterial material in part.Materials)
        {
            ModelMaterial dressed = material;
            if (colour is not null && material.Diffuse is not null)
            {
                dressed = dressed with
                {
                    Diffuse = new TextureRef(Named(colour), AssetKey: colour.Texture.AssetKey),
                    DiffuseTexture = new StoredTexture(colour.Source, colour.Texture, rules),
                    Image = null,
                };
            }

            if (normal is not null && material.Normal is not null)
            {
                dressed = dressed with
                {
                    Normal = new TextureRef(Named(normal), AssetKey: normal.Texture.AssetKey),
                    NormalTexture = new StoredTexture(normal.Source, normal.Texture, rules),
                    NormalImage = null,
                };
            }

            if (tint is { } rgb && !dressed.HasDiffuse)
            {
                dressed = dressed with { Color = Color(rgb) };
            }

            materials.Add(dressed);
        }

        return part.WithMaterials(materials);
    }

    /// <summary>
    /// A rigid part placed in the model's space (<paramref name="placement"/>, row vectors) and
    /// moving wholly with one bone, such as a wheel on its hub. Its own skeleton is dropped.
    /// </summary>
    public static Model Attach(Model part, Matrix4x4 placement, uint bone)
    {
        var meshes = new List<ModelMesh>(part.Meshes.Count);
        foreach (ModelMesh mesh in part.Meshes)
        {
            var positions = new Vector3[mesh.Positions.Length];
            for (int i = 0; i < positions.Length; i++)
            {
                positions[i] = Vector3.Transform(mesh.Positions[i], placement);
            }

            Vector3[]? normals = null;
            if (mesh.Normals is { } stored)
            {
                normals = new Vector3[stored.Length];
                for (int i = 0; i < stored.Length; i++)
                {
                    Vector3 n = Vector3.TransformNormal(stored[i], placement);
                    float length = n.Length();
                    normals[i] = length > 1e-12f ? n / length : stored[i];
                }
            }

            // A mirroring placement turns the triangles inside out: wind them the other way.
            int[] indices = mesh.Indices;
            if (placement.GetDeterminant() < 0)
            {
                indices = (int[])indices.Clone();
                for (int t = 0; t + 2 < indices.Length; t += 3)
                {
                    (indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
                }
            }

            var weights = new byte[positions.Length];
            Array.Fill(weights, (byte)255);
            var skin = new MeshSkin(new ushort[positions.Length], weights, 1, [bone]);
            meshes.Add(new ModelMesh(mesh.Name, positions, indices, normals, mesh.TexCoords, mesh.Material, mesh.Colors, skin));
        }

        return new Model(part.Name, meshes, part.Materials, part.Notes);
    }

    /// <summary>0xRRGGBB as an sRGB colour (0–1, opaque).</summary>
    public static Vector4 Color(uint rgb) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1);

    private static string? Named(TextureHit hit) => PlaceholderNames.IsPlaceholder(hit.Texture.Name) ? null : hit.Texture.Name;
}
