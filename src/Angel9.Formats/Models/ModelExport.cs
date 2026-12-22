using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Angel9.Formats.Imaging;

namespace Angel9.Formats.Models;

/// <summary>
/// Writes models as Wavefront OBJ (with an MTL file and PNG textures) and as binary glTF 2.0
/// (GLB, everything in one file). Both are converted from the game's Z-up axes to the Y-up
/// both formats expect: (x, y, z) becomes (x, z, -y).
/// </summary>
public static class ModelExport
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// A normal map turned from the DirectX style the game is reported to use (green follows v,
    /// downwards) to the OpenGL style glTF and most OBJ readers expect (green up), with opaque alpha.
    /// </summary>
    public static byte[] ToOpenGlNormals(ModelImage normal)
    {
        byte[] rgba = (byte[])normal.Rgba.Clone();
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i + 1] = (byte)(255 - rgba[i + 1]);
            rgba[i + 3] = 255;
        }

        return rgba;
    }

    /// <summary>Z-up to Y-up.</summary>
    public static Vector3 ToYUp(Vector3 v) => new(v.X, v.Z, 0 - v.Y); // 0 - y, not -y: no "-0" in files

    /// <summary>A rotation turned the way <see cref="ToYUp(Vector3)"/> turns positions: its axis converted.</summary>
    public static Quaternion ToYUp(Quaternion q) => new(q.X, q.Z, 0 - q.Y, q.W);

    /// <summary>A transform between model spaces, converted: C⁻¹ · M · C for row vectors, C the Y-up turn.</summary>
    public static Matrix4x4 ToYUp(Matrix4x4 m) => Matrix4x4.Transpose(YUpTurn) * m * YUpTurn;

    /// <summary>(x, y, z) · C = (x, z, −y).</summary>
    private static readonly Matrix4x4 YUpTurn = new(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1);

    /// <summary>
    /// Writes <paramref name="objPath"/>, a .mtl next to it, and a PNG per textured material.
    /// Returns the files written.
    /// </summary>
    /// <param name="textures">Texture files to refer to instead of writing PNGs beside the model.</param>
    public static IReadOnlyList<string> WriteObj(Model model, string objPath, TextureFiles? textures = null)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(objPath))!;
        string stem = Path.GetFileNameWithoutExtension(objPath);
        string mtlName = stem + ".mtl";
        var written = new List<string> { objPath, Path.Combine(directory, mtlName) };

        var obj = new StringBuilder();
        obj.Append("# Exported by Angel9 from ").Append(model.Name).Append(". Y-up, decoded from layouts other tools report (unverified).\n");
        obj.Append("mtllib ").Append(mtlName).Append('\n');
        int baseVertex = 1;
        foreach (ModelMesh mesh in model.Meshes)
        {
            obj.Append("o ").Append(Clean(mesh.Name)).Append('\n');
            foreach (Vector3 p in mesh.Positions.Select(ToYUp))
            {
                obj.Append(Invariant, $"v {p.X:R} {p.Y:R} {p.Z:R}\n");
            }

            if (mesh.TexCoords is not null)
            {
                foreach (Vector2 t in mesh.TexCoords)
                {
                    obj.Append(Invariant, $"vt {t.X:R} {1 - t.Y:R}\n"); // OBJ's v points up
                }
            }

            if (mesh.Normals is not null)
            {
                foreach (Vector3 n in mesh.Normals.Select(ToYUp))
                {
                    obj.Append(Invariant, $"vn {n.X:R} {n.Y:R} {n.Z:R}\n");
                }
            }

            obj.Append("usemtl ").Append(MaterialName(model, mesh)).Append('\n');
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                obj.Append('f');
                for (int k = 0; k < 3; k++)
                {
                    int v = mesh.Indices[i + k] + baseVertex;
                    obj.Append(' ').Append(v.ToString(Invariant));
                    if (mesh.TexCoords is not null || mesh.Normals is not null)
                    {
                        obj.Append('/').Append(mesh.TexCoords is null ? string.Empty : v.ToString(Invariant));
                        if (mesh.Normals is not null)
                        {
                            obj.Append('/').Append(v.ToString(Invariant));
                        }
                    }
                }

                obj.Append('\n');
            }

            baseVertex += mesh.Positions.Length;
        }

        var mtl = new StringBuilder("# Exported by Angel9\n");
        foreach ((ModelMaterial material, int index) in model.Materials.Select((m, i) => (m, i)).Append((new ModelMaterial("default"), -1)))
        {
            string name = index < 0 ? "default" : MaterialName(model, index);
            mtl.Append("newmtl ").Append(name).Append(material.Color is { } kd
                ? string.Create(Invariant, $"\nKd {kd.X:0.###} {kd.Y:0.###} {kd.Z:0.###}\n")
                : "\nKd 1 1 1\n");
            if (index >= 0 && textures?.DiffuseOf(index) is { } diffusePath)
            {
                mtl.Append("map_Kd ").Append(diffusePath).Append('\n');
            }
            else if (material.Image is { } image)
            {
                string png = $"{stem}_{name}.png";
                File.WriteAllBytes(Path.Combine(directory, png), PngWriter.Encode(image.Rgba, image.Width, image.Height));
                written.Add(Path.Combine(directory, png));
                mtl.Append("map_Kd ").Append(png).Append('\n');
            }

            if (index >= 0 && textures?.NormalOf(index) is { } normalPath)
            {
                mtl.Append("map_Bump -bm 1 ").Append(normalPath).Append('\n');
                mtl.Append("norm ").Append(normalPath).Append('\n');
            }
            else if (material.NormalImage is { } normal)
            {
                // Both spellings: Blender reads map_Bump as a normal map, others read norm.
                string png = $"{stem}_{name}_normal.png";
                File.WriteAllBytes(Path.Combine(directory, png), PngWriter.Encode(ToOpenGlNormals(normal), normal.Width, normal.Height));
                written.Add(Path.Combine(directory, png));
                mtl.Append("map_Bump -bm 1 ").Append(png).Append('\n');
                mtl.Append("norm ").Append(png).Append('\n');
            }
        }

        File.WriteAllText(objPath, obj.ToString());
        File.WriteAllText(Path.Combine(directory, mtlName), mtl.ToString());
        return written;
    }

    /// <summary>
    /// Writes the model as one binary FBX 7.4 file, textures inside: the same meshes, skeleton,
    /// skin and clip as <see cref="WriteGlb"/>. See <see cref="Fbx.FbxExport"/>.
    /// </summary>
    public static void WriteFbx(Model model, Stream output, Animation.ClipPose? clip = null, TextureFiles? textures = null) => Fbx.FbxExport.Write(model, output, clip, textures);

    /// <summary>Frames per second an animation is sampled at for GLB and FBX.</summary>
    public const int AnimationRate = 30;

    /// <summary>Frames a clip is sampled at for GLB, its first and last included.</summary>
    public static int FrameCount(Animation.ClipPose clip) => Math.Max(2, (int)MathF.Ceiling(clip.Duration * AnimationRate) + 1);

    /// <summary>
    /// The mover's way from where the clip starts, per frame, as the translation and rotation of
    /// a node above the skeleton (Y-up).
    /// </summary>
    public static (Vector3[] Translation, Quaternion[] Rotation) MoverTrack(Animation.ClipPose clip, int frames, float step)
    {
        var translation = new Vector3[frames];
        var rotation = new Quaternion[frames];
        for (int f = 0; f < frames; f++)
        {
            Matrix4x4 moved = ToYUp(clip.RootMotionSinceStart(f * step));
            if (!Matrix4x4.Decompose(moved, out _, out Quaternion turn, out Vector3 where))
            {
                (turn, where) = (Quaternion.Identity, moved.Translation);
            }

            translation[f] = where;
            rotation[f] = Quaternion.Normalize(turn);
        }

        return (translation, rotation);
    }

    /// <summary>Writes the model as one GLB file, textures embedded as PNG.</summary>
    /// <param name="clip">
    /// A clip to include as an animation; it must be bound to <see cref="Model.Skeleton"/>. With a
    /// skeleton the file has joints and a skin, so the meshes follow the bones.
    /// </param>
    /// <param name="textures">Texture files to refer to instead of embedding; null to embed every decoded texture.</param>
    public static void WriteGlb(Model model, Stream output, Animation.ClipPose? clip = null, TextureFiles? textures = null) =>
        WriteGlb(model, output, clip, rootMotion: false, textures);

    /// <inheritdoc cref="WriteGlb(Model, Stream, Animation.ClipPose?, TextureFiles?)"/>
    /// <param name="rootMotion">
    /// With a clip that moves the character through the world (<see cref="Animation.ClipPose.HasRootMotion"/>),
    /// the joints hang under a "mover" node that carries that movement from where the clip starts,
    /// so the character walks along instead of in place.
    /// </param>
    public static void WriteGlb(Model model, Stream output, Animation.ClipPose? clip, bool rootMotion, TextureFiles? textures = null)
    {
        Skeleton? skeleton = model.IsSkinned ? model.Skeleton : null;
        if (clip is not null && !ReferenceEquals(clip.Skeleton, skeleton))
        {
            throw new ArgumentException("The clip must be bound to the model's skeleton.", nameof(clip));
        }

        bool mover = rootMotion && skeleton is not null && clip is { HasRootMotion: true };

        var binary = new MemoryStream();
        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json))
        {
            var accessors = new List<Action>();
            var bufferViews = new List<(long Offset, long Length, int? Target)>();
            int accessorCount = 0;

            int View(ReadOnlySpan<byte> data, int? target)
            {
                Align(binary, 4);
                bufferViews.Add((binary.Position, data.Length, target));
                binary.Write(data);
                return bufferViews.Count - 1;
            }

            int Accessor(int view, int componentType, int count, string type, Vector3? min = null, Vector3? max = null, bool normalized = false, float? scalarMin = null, float? scalarMax = null)
            {
                accessors.Add(() =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("bufferView", view);
                    writer.WriteNumber("componentType", componentType);
                    if (normalized)
                    {
                        writer.WriteBoolean("normalized", true);
                    }

                    writer.WriteNumber("count", count);
                    writer.WriteString("type", type);
                    if (min is { } lo && max is { } hi)
                    {
                        WriteVector(writer, "min", lo);
                        WriteVector(writer, "max", hi);
                    }

                    if (scalarMin is { } smin && scalarMax is { } smax)
                    {
                        writer.WriteStartArray("min");
                        writer.WriteNumberValue(smin);
                        writer.WriteEndArray();
                        writer.WriteStartArray("max");
                        writer.WriteNumberValue(smax);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndObject();
                });
                return accessorCount++;
            }

            // The four strongest influences of each vertex (glTF viewers read one set), weights
            // summing to 1; bones the skeleton lacks follow the nearest one, as in the viewer.
            (int Joints, int Weights) SkinAttributes(MeshSkin skin, Skeleton bones, Vector3[] positions)
            {
                int[] map = skin.Bind(bones, positions, out _);
                int count = skin.VertexCount;
                byte[] joints = new byte[count * 8];
                byte[] weights = new byte[count * 16];
                Span<(int Bone, float Weight)> top = stackalloc (int, float)[skin.Influences];
                for (int v = 0; v < count; v++)
                {
                    for (int k = 0; k < skin.Influences; k++)
                    {
                        int joint = skin.Joints[(v * skin.Influences) + k];
                        int bone = joint < map.Length ? map[joint] : -1;
                        top[k] = (Math.Max(bone, 0), skin.Weights[(v * skin.Influences) + k]);
                    }

                    top.Sort((a, b) => b.Weight.CompareTo(a.Weight));
                    float total = 0;
                    for (int k = 0; k < Math.Min(4, top.Length); k++)
                    {
                        total += top[k].Weight;
                    }

                    for (int k = 0; k < 4; k++)
                    {
                        (int bone, float weight) = k < top.Length ? top[k] : (0, 0f);
                        float share = total > 0 ? weight / total : k == 0 ? 1 : 0;
                        BinaryPrimitives.WriteUInt16LittleEndian(joints.AsSpan((v * 8) + (k * 2)), (ushort)bone);
                        BinaryPrimitives.WriteSingleLittleEndian(weights.AsSpan((v * 16) + (k * 4)), share);
                    }
                }

                return (Accessor(View(joints, 34962), 5123, count, "VEC4"), Accessor(View(weights, 34962), 5126, count, "VEC4"));
            }

            // Each moved bone's rotation and translation, sampled at AnimationRate; the mover
            // (bone index -1) when asked for.
            List<(int Bone, string Path, int Input, int Output)> AnimationChannels(Animation.ClipPose pose, Skeleton bones)
            {
                int frames = FrameCount(pose);
                float step = pose.Duration > 0 ? pose.Duration / (frames - 1) : 1f / AnimationRate;
                byte[] times = new byte[frames * 4];
                var sampled = new BonePose[frames][];
                for (int f = 0; f < frames; f++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(times.AsSpan(f * 4), f * step);
                    sampled[f] = pose.Sample(f * step);
                }

                int input = Accessor(View(times, null), 5126, frames, "SCALAR", scalarMin: 0, scalarMax: (frames - 1) * step);
                BonePose[] rest = bones.RestPose();
                var result = new List<(int, string, int, int)>();
                for (int b = 0; b < bones.Count; b++)
                {
                    bool rotates = false, moves = false;
                    for (int f = 0; f < frames && !(rotates && moves); f++)
                    {
                        rotates |= MathF.Abs(Quaternion.Dot(sampled[f][b].Rotation, rest[b].Rotation)) < 0.99999f;
                        moves |= Vector3.DistanceSquared(sampled[f][b].Translation, rest[b].Translation) > 1e-10f;
                    }

                    if (rotates)
                    {
                        byte[] values = new byte[frames * 16];
                        for (int f = 0; f < frames; f++)
                        {
                            Quaternion q = ToYUp(sampled[f][b].Rotation);
                            BinaryPrimitives.WriteSingleLittleEndian(values.AsSpan(f * 16), q.X);
                            BinaryPrimitives.WriteSingleLittleEndian(values.AsSpan((f * 16) + 4), q.Y);
                            BinaryPrimitives.WriteSingleLittleEndian(values.AsSpan((f * 16) + 8), q.Z);
                            BinaryPrimitives.WriteSingleLittleEndian(values.AsSpan((f * 16) + 12), q.W);
                        }

                        result.Add((b, "rotation", input, Accessor(View(values, null), 5126, frames, "VEC4")));
                    }

                    if (moves)
                    {
                        Vector3[] values = new Vector3[frames];
                        for (int f = 0; f < frames; f++)
                        {
                            values[f] = ToYUp(sampled[f][b].Translation);
                        }

                        result.Add((b, "translation", input, Accessor(View(Floats(values), null), 5126, frames, "VEC3")));
                    }
                }

                if (mover)
                {
                    (Vector3[] where, Quaternion[] turn) = MoverTrack(pose, frames, step);
                    byte[] turns = new byte[frames * 16];
                    for (int f = 0; f < frames; f++)
                    {
                        BinaryPrimitives.WriteSingleLittleEndian(turns.AsSpan(f * 16), turn[f].X);
                        BinaryPrimitives.WriteSingleLittleEndian(turns.AsSpan((f * 16) + 4), turn[f].Y);
                        BinaryPrimitives.WriteSingleLittleEndian(turns.AsSpan((f * 16) + 8), turn[f].Z);
                        BinaryPrimitives.WriteSingleLittleEndian(turns.AsSpan((f * 16) + 12), turn[f].W);
                    }

                    result.Add((-1, "translation", input, Accessor(View(Floats(where), null), 5126, frames, "VEC3")));
                    result.Add((-1, "rotation", input, Accessor(View(turns, null), 5126, frames, "VEC4")));
                }

                return result;
            }

            // Geometry first, so the JSON can refer to it.
            var meshes = new List<(string Name, int Position, int? Normal, int? TexCoord, int? Colour, int Indices, int Material)>();
            var skinAttributes = new List<(int Joints, int Weights)?>();
            foreach (ModelMesh mesh in model.Meshes)
            {
                skinAttributes.Add(skeleton is not null && mesh.Skin is { } skin ? SkinAttributes(skin, skeleton, mesh.Positions) : null);
                Vector3[] positions = [.. mesh.Positions.Select(ToYUp)];
                var min = positions.Aggregate(new Vector3(float.MaxValue), Vector3.Min);
                var max = positions.Aggregate(new Vector3(float.MinValue), Vector3.Max);
                int position = Accessor(View(Floats(positions), 34962), 5126, positions.Length, "VEC3", min, max);
                int? normal = mesh.Normals is null ? null : Accessor(View(Floats([.. mesh.Normals.Select(n => UnitOrUp(ToYUp(n)))]), 34962), 5126, positions.Length, "VEC3");
                int? texCoord = mesh.TexCoords is null ? null : Accessor(View(Floats(mesh.TexCoords), 34962), 5126, positions.Length, "VEC2");

                // Unsigned bytes, normalized: glTF reads them as 0..1, red first, as stored.
                // A material with a colour of its own says it once, as its base colour.
                int? colour = !mesh.ShowsColors || model.MaterialOf(mesh)?.Color is not null ? null
                    : Accessor(View(MemoryMarshal.AsBytes(mesh.Colors.AsSpan()), 34962), 5121, positions.Length, "VEC4", normalized: true);
                byte[] indices = new byte[mesh.Indices.Length * 4];
                for (int i = 0; i < mesh.Indices.Length; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(indices.AsSpan(i * 4), mesh.Indices[i]);
                }

                int index = Accessor(View(indices, 34963), 5125, mesh.Indices.Length, "SCALAR");
                meshes.Add((mesh.Name, position, normal, texCoord, colour, index, mesh.Material));
            }

            // Each image embedded (a buffer view) or, given texture files, referred to by its path.
            var images = new List<(int? View, string? Uri)>();
            var imageOfMaterial = new int?[model.Materials.Count];
            var normalOfMaterial = new int?[model.Materials.Count];
            for (int m = 0; m < model.Materials.Count; m++)
            {
                if (textures?.DiffuseOf(m) is { } diffusePath)
                {
                    images.Add((null, TextureFiles.Uri(diffusePath)));
                    imageOfMaterial[m] = images.Count - 1;
                }
                else if (model.Materials[m].Image is { } image)
                {
                    images.Add((View(PngWriter.Encode(image.Rgba, image.Width, image.Height), null), null));
                    imageOfMaterial[m] = images.Count - 1;
                }

                if (textures?.NormalOf(m) is { } normalPath)
                {
                    images.Add((null, TextureFiles.Uri(normalPath)));
                    normalOfMaterial[m] = images.Count - 1;
                }
                else if (model.Materials[m].NormalImage is { } normal)
                {
                    images.Add((View(PngWriter.Encode(ToOpenGlNormals(normal), normal.Width, normal.Height), null), null));
                    normalOfMaterial[m] = images.Count - 1;
                }
            }

            // Joints: one node per bone after the mesh nodes, in the converted (Y-up) space, so
            // the skinned vertices, converted too, follow them exactly.
            int? inverseBind = null;
            var channels = new List<(int Bone, string Path, int Input, int Output)>();
            if (skeleton is not null)
            {
                var matrices = new byte[skeleton.Count * 64];
                for (int b = 0; b < skeleton.Count; b++)
                {
                    WriteMatrix(matrices.AsSpan(b * 64), ToYUp(skeleton.InverseBindMatrices[b]));
                }

                inverseBind = Accessor(View(matrices, null), 5126, skeleton.Count, "MAT4");
                if (clip is not null)
                {
                    channels = AnimationChannels(clip, skeleton);
                }
            }

            Align(binary, 4);
            writer.WriteStartObject();
            writer.WriteStartObject("asset");
            writer.WriteString("version", "2.0");
            writer.WriteString("generator", "Angel9");
            writer.WriteEndObject();
            writer.WriteNumber("scene", 0);
            writer.WriteStartArray("scenes");
            writer.WriteStartObject();
            writer.WriteStartArray("nodes");
            for (int i = 0; i < meshes.Count; i++)
            {
                writer.WriteNumberValue(i);
            }

            // glTF wants a skin's joints under one root: a skeleton with several (a body's helper
            // roots, a part's own rig) hangs them under a plain node of its own, as does root
            // motion, which moves that node.
            int[] roots = [.. (skeleton?.Bones ?? []).Where(b => b.Parent < 0).Select(b => b.Index)];
            bool commonRoot = roots.Length > 1 || mover;
            int rootNode = meshes.Count + (skeleton?.Count ?? 0);
            if (commonRoot)
            {
                writer.WriteNumberValue(rootNode);
            }
            else
            {
                foreach (int root in roots)
                {
                    writer.WriteNumberValue(meshes.Count + root);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("nodes");
            for (int i = 0; i < meshes.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("name", meshes[i].Name);
                writer.WriteNumber("mesh", i);
                if (skinAttributes[i] is not null)
                {
                    writer.WriteNumber("skin", 0);
                }

                writer.WriteEndObject();
            }

            if (skeleton is not null)
            {
                var children = new List<int>[skeleton.Count];
                foreach (SkeletonBone bone in skeleton.Bones)
                {
                    if (bone.Parent >= 0)
                    {
                        (children[bone.Parent] ??= []).Add(bone.Index);
                    }
                }

                foreach (SkeletonBone bone in skeleton.Bones)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", bone.DisplayName);
                    if (children[bone.Index] is { } kids)
                    {
                        writer.WriteStartArray("children");
                        foreach (int kid in kids)
                        {
                            writer.WriteNumberValue(meshes.Count + kid);
                        }

                        writer.WriteEndArray();
                    }

                    WriteRotation(writer, ToYUp(bone.Rotation));
                    WriteVector(writer, "translation", ToYUp(bone.Translation));
                    writer.WriteEndObject();
                }

                if (commonRoot)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", mover ? "mover" : "skeleton");
                    writer.WriteStartArray("children");
                    foreach (int root in roots)
                    {
                        writer.WriteNumberValue(meshes.Count + root);
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();

            if (skeleton is not null)
            {
                writer.WriteStartArray("skins");
                writer.WriteStartObject();
                writer.WriteNumber("inverseBindMatrices", inverseBind!.Value);
                if (commonRoot)
                {
                    writer.WriteNumber("skeleton", rootNode);
                }

                writer.WriteStartArray("joints");
                for (int b = 0; b < skeleton.Count; b++)
                {
                    writer.WriteNumberValue(meshes.Count + b);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            if (clip is not null && channels.Count > 0)
            {
                writer.WriteStartArray("animations");
                writer.WriteStartObject();
                writer.WriteString("name", clip.Clip.ShortName);
                writer.WriteStartArray("samplers");
                foreach ((_, _, int input, int values) in channels)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("input", input);
                    writer.WriteNumber("output", values);
                    writer.WriteString("interpolation", "LINEAR");
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteStartArray("channels");
                for (int c = 0; c < channels.Count; c++)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("sampler", c);
                    writer.WriteStartObject("target");
                    writer.WriteNumber("node", channels[c].Bone < 0 ? rootNode : meshes.Count + channels[c].Bone);
                    writer.WriteString("path", channels[c].Path);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            writer.WriteStartArray("meshes");
            int meshIndex = 0;
            foreach ((string name, int position, int? normal, int? texCoord, int? colour, int indices, int material) in meshes)
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteStartArray("primitives");
                writer.WriteStartObject();
                writer.WriteStartObject("attributes");
                writer.WriteNumber("POSITION", position);
                if (skinAttributes[meshIndex++] is { } skinned)
                {
                    writer.WriteNumber("JOINTS_0", skinned.Joints);
                    writer.WriteNumber("WEIGHTS_0", skinned.Weights);
                }

                if (normal is { } n)
                {
                    writer.WriteNumber("NORMAL", n);
                }

                if (texCoord is { } t)
                {
                    writer.WriteNumber("TEXCOORD_0", t);
                }

                if (colour is { } c)
                {
                    writer.WriteNumber("COLOR_0", c);
                }

                writer.WriteEndObject();
                writer.WriteNumber("indices", indices);
                if (material >= 0 && material < model.Materials.Count)
                {
                    writer.WriteNumber("material", material);
                }

                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (model.Materials.Count > 0)
            {
                writer.WriteStartArray("materials");
                for (int m = 0; m < model.Materials.Count; m++)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", model.Materials[m].Name);
                    writer.WriteBoolean("doubleSided", true);
                    writer.WriteStartObject("pbrMetallicRoughness");
                    writer.WriteNumber("metallicFactor", 0);
                    writer.WriteNumber("roughnessFactor", 1);
                    if (model.Materials[m].Color is { } factor)
                    {
                        // glTF base colours are linear; the material's colour is sRGB.
                        writer.WriteStartArray("baseColorFactor");
                        writer.WriteNumberValue(MathF.Pow(factor.X, 2.2f));
                        writer.WriteNumberValue(MathF.Pow(factor.Y, 2.2f));
                        writer.WriteNumberValue(MathF.Pow(factor.Z, 2.2f));
                        writer.WriteNumberValue(factor.W);
                        writer.WriteEndArray();
                    }

                    if (imageOfMaterial[m] is { } texture)
                    {
                        writer.WriteStartObject("baseColorTexture");
                        writer.WriteNumber("index", texture);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                    if (normalOfMaterial[m] is { } normalTexture)
                    {
                        writer.WriteStartObject("normalTexture");
                        writer.WriteNumber("index", normalTexture);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (images.Count > 0)
            {
                writer.WriteStartArray("images");
                foreach ((int? view, string? uri) in images)
                {
                    writer.WriteStartObject();
                    if (uri is not null)
                    {
                        writer.WriteString("uri", uri);
                    }
                    else
                    {
                        writer.WriteNumber("bufferView", view!.Value);
                        writer.WriteString("mimeType", "image/png");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteStartArray("textures");
                for (int i = 0; i < images.Count; i++)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("source", i);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteStartArray("accessors");
            foreach (Action accessor in accessors)
            {
                accessor();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("bufferViews");
            foreach ((long offset, long length, int? target) in bufferViews)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", offset);
                writer.WriteNumber("byteLength", length);
                if (target is { } t)
                {
                    writer.WriteNumber("target", t);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("buffers");
            writer.WriteStartObject();
            writer.WriteNumber("byteLength", binary.Length);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        // JSON chunk padded with spaces, binary chunk with zeros, both to 4 bytes.
        while (json.Length % 4 != 0)
        {
            json.WriteByte((byte)' ');
        }

        Align(binary, 4);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x46546C67); // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], (uint)(12 + 8 + json.Length + 8 + binary.Length));
        output.Write(header);
        WriteChunk(output, 0x4E4F534A, json); // "JSON"
        WriteChunk(output, 0x004E4942, binary); // "BIN\0"
    }

    /// <summary>glTF wants unit normals; a zero normal would become NaN.</summary>
    private static Vector3 UnitOrUp(Vector3 normal)
    {
        float length = normal.Length();
        return length > 1e-12f && float.IsFinite(length) ? normal / length : Vector3.UnitY;
    }

    private static void WriteChunk(Stream output, uint type, MemoryStream data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], type);
        output.Write(header);
        output.Write(data.GetBuffer().AsSpan(0, (int)data.Length));
    }

    private static void WriteRotation(Utf8JsonWriter writer, Quaternion q)
    {
        q = Quaternion.Normalize(q);
        writer.WriteStartArray("rotation");
        writer.WriteNumberValue(q.X);
        writer.WriteNumberValue(q.Y);
        writer.WriteNumberValue(q.Z);
        writer.WriteNumberValue(q.W);
        writer.WriteEndArray();
    }

    /// <summary>A row-vector matrix as glTF stores its column-vector transpose: column-major, which is these rows in order.</summary>
    private static void WriteMatrix(Span<byte> target, Matrix4x4 m)
    {
        ReadOnlySpan<float> values = [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];
        for (int i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(target[(i * 4)..], values[i]);
        }
    }

    private static void WriteVector(Utf8JsonWriter writer, string name, Vector3 v)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(v.X);
        writer.WriteNumberValue(v.Y);
        writer.WriteNumberValue(v.Z);
        writer.WriteEndArray();
    }

    private static byte[] Floats(ReadOnlySpan<Vector3> values)
    {
        byte[] data = new byte[values.Length * 12];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 12), values[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((i * 12) + 4), values[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((i * 12) + 8), values[i].Z);
        }

        return data;
    }

    private static byte[] Floats(ReadOnlySpan<Vector2> values)
    {
        byte[] data = new byte[values.Length * 8];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 8), values[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((i * 8) + 4), values[i].Y);
        }

        return data;
    }

    private static void Align(MemoryStream stream, int alignment)
    {
        while (stream.Length % alignment != 0)
        {
            stream.WriteByte(0);
        }

        stream.Position = stream.Length;
    }

    private static string MaterialName(Model model, ModelMesh mesh) =>
        mesh.Material >= 0 && mesh.Material < model.Materials.Count ? MaterialName(model, mesh.Material) : "default";

    private static string MaterialName(Model model, int index) => $"m{index}_{Clean(model.Materials[index].Name)}";

    private static string Clean(string name)
    {
        string clean = new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')]);
        return clean.Length == 0 ? "_" : clean;
    }
}
