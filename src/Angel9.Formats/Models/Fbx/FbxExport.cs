using System.Numerics;
using Angel9.Formats.Animation;
using Angel9.Formats.Imaging;

namespace Angel9.Formats.Models.Fbx;

/// <summary>
/// Writes a model as binary FBX 7.4: meshes with normals, texture coordinates and colours,
/// materials with their textures embedded as PNG, and with a skeleton its bones (LimbNode),
/// a skin per mesh, the bind pose and one clip as an animation stack. Like GLB, it is turned
/// from the game's Z-up to Y-up, (x, y, z) becoming (x, z, -y), and its unit is the metre.
/// </summary>
public static class FbxExport
{
    /// <summary>FBX time ticks per second.</summary>
    public const long TicksPerSecond = 46_186_158_000;

    /// <summary>Models whose data would come near 4 GB are written as FBX 7.5, which has 64-bit offsets.</summary>
    private const long Version75Above = 3L << 30;

    /// <summary>Writes the model as one FBX file, textures inside.</summary>
    /// <param name="clip">A clip to include as an animation; it must be bound to <see cref="Model.Skeleton"/>.</param>
    /// <param name="textures">Texture files to refer to instead of embedding; null to embed every decoded texture.</param>
    public static void Write(Model model, Stream output, ClipPose? clip = null, TextureFiles? textures = null)
    {
        Skeleton? skeleton = model.IsSkinned ? model.Skeleton : null;
        if (clip is not null && !ReferenceEquals(clip.Skeleton, skeleton))
        {
            throw new ArgumentException("The clip must be bound to the model's skeleton.", nameof(clip));
        }

        IReadOnlyList<FbxNode> nodes = new Scene(model, skeleton, clip, textures).Build();
        int version = Estimate(model) > Version75Above ? FbxBinary.Version75 : FbxBinary.Version74;
        if (output.CanSeek)
        {
            FbxBinary.Write(output, nodes, version);
            return;
        }

        using var buffer = new MemoryStream();
        FbxBinary.Write(buffer, nodes, version);
        buffer.Position = 0;
        buffer.CopyTo(output);
    }

    /// <summary>
    /// XYZ Euler angles in degrees, as FBX's default rotation order applies them (X first,
    /// then Y, then Z), for a rotation.
    /// </summary>
    public static Vector3 ToEulerXyz(Quaternion q)
    {
        // Row-vector matrix M is the transpose of the column-vector R = Rz·Ry·Rx; R[i][j] = M[j][i].
        Matrix4x4 m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        float r20 = m.M13, r21 = m.M23, r22 = m.M33, r10 = m.M12, r00 = m.M11, r12 = m.M32, r11 = m.M22;
        float y = MathF.Asin(Math.Clamp(0 - r20, -1f, 1f));
        float x, z;
        if (MathF.Abs(r20) < 0.99999f)
        {
            x = MathF.Atan2(r21, r22);
            z = MathF.Atan2(r10, r00);
        }
        else
        {
            // Gimbal lock: only X + Z (or X − Z) is known; put it all on X.
            x = MathF.Atan2(0 - r12, r11);
            z = 0;
        }

        const float Degrees = 180 / MathF.PI;
        return new Vector3(x * Degrees, y * Degrees, z * Degrees);
    }

    /// <summary>The rotation XYZ Euler angles in degrees stand for: X applied first.</summary>
    public static Quaternion FromEulerXyz(Vector3 degrees)
    {
        const float Radians = MathF.PI / 180;
        Quaternion x = Quaternion.CreateFromAxisAngle(Vector3.UnitX, degrees.X * Radians);
        Quaternion y = Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees.Y * Radians);
        Quaternion z = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees.Z * Radians);
        return Quaternion.Concatenate(Quaternion.Concatenate(x, y), z);
    }

    /// <summary>A row-vector matrix as FBX stores a matrix: 16 doubles, translation at 12–14.</summary>
    public static double[] MatrixValues(Matrix4x4 m) =>
        [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    /// <summary>About how many bytes the file takes, to pick 7.4 or 7.5.</summary>
    private static long Estimate(Model model)
    {
        long bytes = 0;
        foreach (ModelMesh mesh in model.Meshes)
        {
            bytes += (long)mesh.Positions.Length * 24 * 4; // positions, normals, coordinates, colours
            bytes += (long)mesh.Indices.Length * 12;
            if (mesh.Skin is not null)
            {
                bytes += (long)mesh.Positions.Length * mesh.Skin.Influences * 12;
            }
        }

        foreach (ModelMaterial material in model.Materials)
        {
            bytes += (material.Image?.Rgba.LongLength ?? 0) + (material.NormalImage?.Rgba.LongLength ?? 0);
        }

        return bytes;
    }

    /// <summary>The objects and connections of one file.</summary>
    private sealed class Scene(Model model, Skeleton? skeleton, ClipPose? clip, TextureFiles? files)
    {
        private readonly FbxNode _objects = new("Objects");
        private readonly FbxNode _connections = new("Connections");
        private readonly Dictionary<string, int> _counts = [];
        private long _nextId = 1_000_000;

        public IReadOnlyList<FbxNode> Build()
        {
            // Meshes, each a model node holding a geometry, under the scene's root.
            var meshModels = new long[model.Meshes.Count];
            long?[] materials = Materials();
            for (int i = 0; i < model.Meshes.Count; i++)
            {
                ModelMesh mesh = model.Meshes[i];
                long modelId = ModelNode(mesh.Name, "Mesh", Vector3.Zero, Quaternion.Identity, Vector3.One);
                Connect(modelId, 0);
                long geometry = Geometry(mesh, model.MaterialOf(mesh) is not null && materials[mesh.Material] is not null);
                Connect(geometry, modelId);
                _geometryOf[modelId] = geometry;
                if (mesh.Material >= 0 && mesh.Material < materials.Length && materials[mesh.Material] is { } material)
                {
                    Connect(material, modelId);
                }

                meshModels[i] = modelId;
            }

            // Bones, each a LimbNode model, with skins binding the meshes to them.
            long[] bones = [];
            if (skeleton is not null)
            {
                bones = Bones(skeleton);
                for (int i = 0; i < model.Meshes.Count; i++)
                {
                    if (model.Meshes[i].Skin is { } skin)
                    {
                        long skinId = Skin(model.Meshes[i], skin, skeleton, bones);
                        Connect(skinId, GeometryOf(meshModels[i]));
                    }
                }

                BindPose(skeleton, bones, meshModels);
            }

            string? stackName = null;
            if (clip is not null && skeleton is not null)
            {
                stackName = Animation(clip, skeleton, bones);
            }

            return Document(stackName);
        }

        private readonly Dictionary<long, long> _geometryOf = [];

        private long GeometryOf(long modelId) => _geometryOf[modelId];

        private long NewId() => _nextId++;

        private void Connect(long child, long parent) => _connections.Add("C", "OO", child, parent);

        private void Connect(long child, long parent, string property) => _connections.Add("C", "OP", child, parent, property);

        private FbxNode Object(string type, long id, string name, string className, string subclass)
        {
            _counts[type] = _counts.GetValueOrDefault(type) + 1;
            return _objects.Add(type, id, Clean(name) + "\0\u0001" + className, subclass);
        }

        private static string Clean(string name) => name.Replace('\0', '_').Replace('\u0001', '_');

        private static void P(FbxNode properties, string name, string type, string label, string flags, params object[] values) =>
            properties.Add("P", [name, type, label, flags, .. values]);

        private static void P(FbxNode properties, string name, string type, string label, string flags, Vector3 value) =>
            P(properties, name, type, label, flags, (double)value.X, (double)value.Y, (double)value.Z);

        private long ModelNode(string name, string subclass, Vector3 translation, Quaternion rotation, Vector3 scale)
        {
            long id = NewId();
            FbxNode node = Object("Model", id, name, "Model", subclass);
            node.Add("Version", 232);
            FbxNode properties = node.Add("Properties70");
            P(properties, "Lcl Translation", "Lcl Translation", string.Empty, "A", translation);
            P(properties, "Lcl Rotation", "Lcl Rotation", string.Empty, "A", ToEulerXyz(rotation));
            P(properties, "Lcl Scaling", "Lcl Scaling", string.Empty, "A", scale);
            P(properties, "DefaultAttributeIndex", "int", "Integer", string.Empty, 0);
            P(properties, "InheritType", "enum", string.Empty, string.Empty, 1);
            node.Add("MultiLayer", 0);
            node.Add("MultiTake", 0);
            node.Add("Shading", true);
            node.Add("Culling", "CullingOff");
            return id;
        }

        private long Geometry(ModelMesh mesh, bool hasMaterial)
        {
            long id = NewId();
            FbxNode geometry = Object("Geometry", id, mesh.Name, "Geometry", "Mesh");
            geometry.Add("Properties70");
            geometry.Add("GeometryVersion", 124);
            var vertices = new double[mesh.Positions.Length * 3];
            for (int v = 0; v < mesh.Positions.Length; v++)
            {
                Vector3 p = ModelExport.ToYUp(mesh.Positions[v]);
                (vertices[v * 3], vertices[(v * 3) + 1], vertices[(v * 3) + 2]) = (p.X, p.Y, p.Z);
            }

            geometry.Add("Vertices", vertices);

            // Triangles; the last corner of each polygon is stored as its index's complement.
            int[] polygons = new int[mesh.Indices.Length];
            for (int i = 0; i < polygons.Length; i++)
            {
                polygons[i] = i % 3 == 2 ? ~mesh.Indices[i] : mesh.Indices[i];
            }

            geometry.Add("PolygonVertexIndex", polygons);
            var layers = new List<string>();
            if (mesh.Normals is { } normals)
            {
                var values = new double[normals.Length * 3];
                for (int v = 0; v < normals.Length; v++)
                {
                    Vector3 n = ModelExport.ToYUp(normals[v]);
                    float length = n.Length();
                    n = length > 1e-12f && float.IsFinite(length) ? n / length : Vector3.UnitY;
                    (values[v * 3], values[(v * 3) + 1], values[(v * 3) + 2]) = (n.X, n.Y, n.Z);
                }

                FbxNode layer = geometry.Add("LayerElementNormal", 0);
                layer.Add("Version", 101);
                layer.Add("Name", string.Empty);
                layer.Add("MappingInformationType", "ByVertice");
                layer.Add("ReferenceInformationType", "Direct");
                layer.Add("Normals", values);
                layers.Add("LayerElementNormal");
            }

            if (mesh.TexCoords is { } coordinates)
            {
                var values = new double[coordinates.Length * 2];
                for (int v = 0; v < coordinates.Length; v++)
                {
                    (values[v * 2], values[(v * 2) + 1]) = (coordinates[v].X, 1 - coordinates[v].Y); // FBX's v points up
                }

                FbxNode layer = geometry.Add("LayerElementUV", 0);
                layer.Add("Version", 101);
                layer.Add("Name", "UVMap");
                layer.Add("MappingInformationType", "ByPolygonVertex");
                layer.Add("ReferenceInformationType", "IndexToDirect");
                layer.Add("UV", values);
                layer.Add("UVIndex", (int[])mesh.Indices.Clone());
                layers.Add("LayerElementUV");
            }

            // As in GLB: colours only where nothing else colours the mesh.
            if (mesh.ShowsColors && model.MaterialOf(mesh)?.Color is null)
            {
                uint[] colours = mesh.Colors!;
                var values = new double[colours.Length * 4];
                for (int v = 0; v < colours.Length; v++)
                {
                    uint c = colours[v];
                    values[v * 4] = (c & 0xFF) / 255.0;
                    values[(v * 4) + 1] = ((c >> 8) & 0xFF) / 255.0;
                    values[(v * 4) + 2] = ((c >> 16) & 0xFF) / 255.0;
                    values[(v * 4) + 3] = (c >> 24) / 255.0;
                }

                FbxNode layer = geometry.Add("LayerElementColor", 0);
                layer.Add("Version", 101);
                layer.Add("Name", "Colors");
                layer.Add("MappingInformationType", "ByPolygonVertex");
                layer.Add("ReferenceInformationType", "IndexToDirect");
                layer.Add("Colors", values);
                layer.Add("ColorIndex", (int[])mesh.Indices.Clone());
                layers.Add("LayerElementColor");
            }

            if (hasMaterial)
            {
                FbxNode layer = geometry.Add("LayerElementMaterial", 0);
                layer.Add("Version", 101);
                layer.Add("Name", string.Empty);
                layer.Add("MappingInformationType", "AllSame");
                layer.Add("ReferenceInformationType", "IndexToDirect");
                layer.Add("Materials", new[] { 0 });
                layers.Add("LayerElementMaterial");
            }

            FbxNode layer0 = geometry.Add("Layer", 0);
            layer0.Add("Version", 100);
            foreach (string type in layers)
            {
                FbxNode element = layer0.Add("LayerElement");
                element.Add("Type", type);
                element.Add("TypedIndex", 0);
            }

            return id;
        }

        /// <summary>Each material's id, with its textures embedded; null where the model has none at that index.</summary>
        private long?[] Materials()
        {
            var ids = new long?[model.Materials.Count];
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int m = 0; m < model.Materials.Count; m++)
            {
                ModelMaterial material = model.Materials[m];
                long id = NewId();
                FbxNode node = Object("Material", id, material.Name, "Material", string.Empty);
                node.Add("Version", 102);
                node.Add("ShadingModel", "phong");
                node.Add("MultiLayer", 0);
                FbxNode properties = node.Add("Properties70");
                Vector4 colour = material.Color ?? Vector4.One;
                P(properties, "DiffuseColor", "Color", string.Empty, "A", new Vector3(colour.X, colour.Y, colour.Z));
                P(properties, "DiffuseFactor", "Number", string.Empty, "A", 1.0);
                P(properties, "SpecularColor", "Color", string.Empty, "A", Vector3.Zero);
                P(properties, "SpecularFactor", "Number", string.Empty, "A", 0.0);
                P(properties, "Opacity", "double", "Number", string.Empty, (double)colour.W);
                if (files?.DiffuseOf(m) is { } diffusePath)
                {
                    Connect(Texture(UniqueName(names, Path.GetFileNameWithoutExtension(diffusePath)), null, diffusePath), id, "DiffuseColor");
                }
                else if (material.Image is { } image)
                {
                    long texture = Texture(UniqueName(names, $"{material.Diffuse?.Name ?? material.Name}"), PngWriter.Encode(image.Rgba, image.Width, image.Height));
                    Connect(texture, id, "DiffuseColor");
                }

                if (files?.NormalOf(m) is { } normalPath)
                {
                    Connect(Texture(UniqueName(names, Path.GetFileNameWithoutExtension(normalPath)), null, normalPath), id, "NormalMap");
                }
                else if (material.NormalImage is { } normal)
                {
                    long texture = Texture(UniqueName(names, $"{material.Normal?.Name ?? material.Name}_normal"), PngWriter.Encode(ModelExport.ToOpenGlNormals(normal), normal.Width, normal.Height));
                    Connect(texture, id, "NormalMap");
                }

                ids[m] = id;
            }

            return ids;
        }

        private static string UniqueName(HashSet<string> used, string name)
        {
            string clean = new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_')]);
            clean = clean.Length == 0 ? "texture" : clean;
            string unique = clean;
            for (int n = 2; !used.Add(unique); n++)
            {
                unique = $"{clean}_{n}";
            }

            return unique;
        }

        /// <summary>
        /// A texture: its picture embedded as a video clip's content, or (with <paramref name="path"/>)
        /// a file beside the model that it names.
        /// </summary>
        private long Texture(string name, byte[]? png, string? path = null)
        {
            string file = path ?? name + ".png";
            long videoId = NewId();
            FbxNode video = Object("Video", videoId, name, "Video", "Clip");
            video.Add("Type", "Clip");
            FbxNode videoProperties = video.Add("Properties70");
            P(videoProperties, "Path", "KString", "XRefUrl", string.Empty, file);
            video.Add("UseMipMap", 0);
            video.Add("Filename", file);
            video.Add("RelativeFilename", file);
            if (png is not null)
            {
                video.Add("Content", png);
            }

            long textureId = NewId();
            FbxNode texture = Object("Texture", textureId, name, "Texture", string.Empty);
            texture.Add("Type", "TextureVideoClip");
            texture.Add("Version", 202);
            texture.Add("TextureName", name + "\0\u0001Texture");
            FbxNode properties = texture.Add("Properties70");
            P(properties, "UseMaterial", "bool", string.Empty, string.Empty, 1);
            texture.Add("Media", name + "\0\u0001Video");
            texture.Add("FileName", file);
            texture.Add("RelativeFilename", file);
            texture.Add("ModelUVTranslation", 0.0, 0.0);
            texture.Add("ModelUVScaling", 1.0, 1.0);
            texture.Add("Texture_Alpha_Source", "None");
            texture.Add("Cropping", 0, 0, 0, 0);
            Connect(videoId, textureId);
            return textureId;
        }

        /// <summary>A LimbNode per bone, hung as the skeleton is; several roots go under one plain node, as in GLB.</summary>
        private long[] Bones(Skeleton bones)
        {
            var ids = new long[bones.Count];
            int[] roots = [.. bones.Bones.Where(b => b.Parent < 0 || b.Parent >= b.Index).Select(b => b.Index)];
            long top = 0;
            if (roots.Length > 1)
            {
                top = ModelNode("skeleton", "Null", Vector3.Zero, Quaternion.Identity, Vector3.One);
                long attribute = NewId();
                FbxNode node = Object("NodeAttribute", attribute, "skeleton", "NodeAttribute", "Null");
                node.Add("TypeFlags", "Null");
                Connect(attribute, top);
                Connect(top, 0);
            }

            foreach (SkeletonBone bone in bones.Bones)
            {
                Vector3 scale = new(bone.Scale.X, bone.Scale.Z, bone.Scale.Y);
                ids[bone.Index] = ModelNode(bone.DisplayName, "LimbNode", ModelExport.ToYUp(bone.Translation), ModelExport.ToYUp(bone.Rotation), scale);
                long attribute = NewId();
                FbxNode node = Object("NodeAttribute", attribute, bone.DisplayName, "NodeAttribute", "LimbNode");
                node.Add("TypeFlags", "Skeleton");
                Connect(attribute, ids[bone.Index]);
            }

            foreach (SkeletonBone bone in bones.Bones)
            {
                bool root = bone.Parent < 0 || bone.Parent >= bone.Index;
                Connect(ids[bone.Index], root ? top : ids[bone.Parent]);
            }

            return ids;
        }

        /// <summary>The bone's place in model space at bind time, turned to Y-up.</summary>
        private static Matrix4x4 BindOf(Skeleton bones, int bone) =>
            Matrix4x4.Invert(ModelExport.ToYUp(bones.InverseBindMatrices[bone]), out Matrix4x4 bind) ? bind : ModelExport.ToYUp(bones.BindMatrices[bone]);

        /// <summary>A skin deformer with a cluster per bone that weights any of the mesh's vertices.</summary>
        private long Skin(ModelMesh mesh, MeshSkin skin, Skeleton bones, long[] boneIds)
        {
            int[] map = skin.Bind(bones, mesh.Positions, out _);
            var indexes = new List<int>[bones.Count];
            var weights = new List<double>[bones.Count];
            Span<(int Bone, float Weight)> influences = stackalloc (int, float)[skin.Influences];
            for (int v = 0; v < skin.VertexCount; v++)
            {
                int count = 0;
                float total = 0;
                for (int k = 0; k < skin.Influences; k++)
                {
                    byte weight = skin.Weights[(v * skin.Influences) + k];
                    int joint = skin.Joints[(v * skin.Influences) + k];
                    int bone = joint < map.Length ? map[joint] : -1;
                    if (weight == 0 || bone < 0)
                    {
                        continue;
                    }

                    // Two palette entries can land on one bone; they add up.
                    int existing = -1;
                    for (int e = 0; e < count; e++)
                    {
                        existing = influences[e].Bone == bone ? e : existing;
                    }

                    if (existing >= 0)
                    {
                        influences[existing].Weight += weight;
                    }
                    else
                    {
                        influences[count++] = (bone, weight);
                    }

                    total += weight;
                }

                if (count == 0)
                {
                    influences[count++] = (Math.Max(0, map.Length > 0 ? map[0] : 0), 1);
                    total = 1;
                }

                for (int k = 0; k < count; k++)
                {
                    int bone = influences[k].Bone;
                    (indexes[bone] ??= []).Add(v);
                    (weights[bone] ??= []).Add(influences[k].Weight / total);
                }
            }

            long skinId = NewId();
            FbxNode node = Object("Deformer", skinId, mesh.Name, "Deformer", "Skin");
            node.Add("Version", 101);
            node.Add("Link_DeformAcuracy", 50.0);
            for (int b = 0; b < bones.Count; b++)
            {
                if (indexes[b] is not { } vertexList)
                {
                    continue;
                }

                Matrix4x4 bind = BindOf(bones, b);
                Matrix4x4.Invert(bind, out Matrix4x4 inverse);
                long clusterId = NewId();
                FbxNode cluster = Object("Deformer", clusterId, bones.Bones[b].DisplayName, "SubDeformer", "Cluster");
                cluster.Add("Version", 100);
                cluster.Add("UserData", string.Empty, string.Empty);
                cluster.Add("Indexes", vertexList.ToArray());
                cluster.Add("Weights", weights[b].ToArray());
                cluster.Add("Transform", MatrixValues(inverse)); // the mesh (at the origin) in the bone's space
                cluster.Add("TransformLink", MatrixValues(bind));
                Connect(clusterId, skinId);
                Connect(boneIds[b], clusterId);
            }

            return skinId;
        }

        private void BindPose(Skeleton bones, long[] boneIds, long[] meshModels)
        {
            long id = NewId();
            FbxNode pose = Object("Pose", id, "BindPose", "Pose", "BindPose");
            pose.Add("Type", "BindPose");
            pose.Add("Version", 100);
            pose.Add("NbPoseNodes", meshModels.Length + boneIds.Length);
            foreach (long mesh in meshModels)
            {
                FbxNode node = pose.Add("PoseNode");
                node.Add("Node", mesh);
                node.Add("Matrix", MatrixValues(Matrix4x4.Identity));
            }

            for (int b = 0; b < boneIds.Length; b++)
            {
                FbxNode node = pose.Add("PoseNode");
                node.Add("Node", boneIds[b]);
                node.Add("Matrix", MatrixValues(BindOf(bones, b)));
            }
        }

        /// <summary>One stack and layer; curves for each bone the clip turns, moves or scales, sampled like GLB.</summary>
        private string Animation(ClipPose pose, Skeleton bones, long[] boneIds)
        {
            int frames = Math.Max(2, (int)MathF.Ceiling(pose.Duration * ModelExport.AnimationRate) + 1);
            float step = pose.Duration > 0 ? pose.Duration / (frames - 1) : 1f / ModelExport.AnimationRate;
            var times = new long[frames];
            var sampled = new BonePose[frames][];
            for (int f = 0; f < frames; f++)
            {
                double seconds = pose.Duration > 0 ? f * (double)pose.Duration / (frames - 1) : f / (double)ModelExport.AnimationRate;
                times[f] = (long)Math.Round(seconds * TicksPerSecond);
                sampled[f] = pose.Sample(f * step);
            }

            long stop = times[^1];
            string name = pose.Clip.ShortName;
            _stop = stop;
            long stackId = NewId();
            FbxNode stack = Object("AnimationStack", stackId, name, "AnimStack", string.Empty);
            FbxNode stackProperties = stack.Add("Properties70");
            P(stackProperties, "LocalStart", "KTime", "Time", string.Empty, 0L);
            P(stackProperties, "LocalStop", "KTime", "Time", string.Empty, stop);
            P(stackProperties, "ReferenceStart", "KTime", "Time", string.Empty, 0L);
            P(stackProperties, "ReferenceStop", "KTime", "Time", string.Empty, stop);
            long layerId = NewId();
            Object("AnimationLayer", layerId, "BaseLayer", "AnimLayer", string.Empty);
            Connect(layerId, stackId);

            BonePose[] rest = bones.RestPose();
            for (int b = 0; b < bones.Count; b++)
            {
                bool rotates = false, moves = false, scales = false;
                for (int f = 0; f < frames; f++)
                {
                    rotates |= MathF.Abs(Quaternion.Dot(sampled[f][b].Rotation, rest[b].Rotation)) < 0.99999f;
                    moves |= Vector3.DistanceSquared(sampled[f][b].Translation, rest[b].Translation) > 1e-10f;
                    scales |= Vector3.DistanceSquared(sampled[f][b].Scale, rest[b].Scale) > 1e-10f;
                }

                if (rotates)
                {
                    var values = new Vector3[frames];
                    Vector3 previous = default;
                    for (int f = 0; f < frames; f++)
                    {
                        values[f] = Continuous(ToEulerXyz(ModelExport.ToYUp(sampled[f][b].Rotation)), previous, f == 0);
                        previous = values[f];
                    }

                    Curves(layerId, boneIds[b], "Lcl Rotation", "R", times, values);
                }

                if (moves)
                {
                    Curves(layerId, boneIds[b], "Lcl Translation", "T", times, [.. sampled.Select(s => ModelExport.ToYUp(s[b].Translation))]);
                }

                if (scales)
                {
                    Curves(layerId, boneIds[b], "Lcl Scaling", "S", times, [.. sampled.Select(s => new Vector3(s[b].Scale.X, s[b].Scale.Z, s[b].Scale.Y))]);
                }
            }

            return name;
        }

        private long _stop;

        /// <summary>
        /// Of the two Euler triples for a rotation, and their turns by whole circles, the one
        /// nearest <paramref name="previous"/>, so linear keys do not spin the long way round.
        /// </summary>
        private static Vector3 Continuous(Vector3 euler, Vector3 previous, bool first)
        {
            if (first)
            {
                return euler;
            }

            Vector3 a = Unwrap(euler, previous);
            Vector3 b = Unwrap(new Vector3(euler.X + 180, 180 - euler.Y, euler.Z + 180), previous);
            return Vector3.DistanceSquared(a, previous) <= Vector3.DistanceSquared(b, previous) ? a : b;
        }

        private static Vector3 Unwrap(Vector3 value, Vector3 near) =>
            new(Near(value.X, near.X), Near(value.Y, near.Y), Near(value.Z, near.Z));

        private static float Near(float angle, float near) => angle + (360 * MathF.Round((near - angle) / 360));

        private void Curves(long layerId, long boneId, string property, string shortName, long[] times, Vector3[] values)
        {
            long nodeId = NewId();
            FbxNode curveNode = Object("AnimationCurveNode", nodeId, shortName, "AnimCurveNode", string.Empty);
            FbxNode properties = curveNode.Add("Properties70");
            P(properties, "d|X", "Number", string.Empty, "A", (double)values[0].X);
            P(properties, "d|Y", "Number", string.Empty, "A", (double)values[0].Y);
            P(properties, "d|Z", "Number", string.Empty, "A", (double)values[0].Z);
            Connect(nodeId, layerId);
            Connect(nodeId, boneId, property);
            for (int axis = 0; axis < 3; axis++)
            {
                float[] keys = [.. values.Select(v => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z)];
                long curveId = NewId();
                FbxNode curve = Object("AnimationCurve", curveId, string.Empty, "AnimCurve", string.Empty);
                curve.Add("Default", (double)keys[0]);
                curve.Add("KeyVer", 4008);
                curve.Add("KeyTime", (long[])times.Clone());
                curve.Add("KeyValueFloat", keys);
                curve.Add("KeyAttrFlags", new[] { 0x4 }); // linear between keys
                curve.Add("KeyAttrDataFloat", new float[] { 0, 0, 0, 0 });
                curve.Add("KeyAttrRefCount", new[] { times.Length });
                Connect(curveId, nodeId, axis == 0 ? "d|X" : axis == 1 ? "d|Y" : "d|Z");
            }
        }

        /// <summary>The whole file around the objects: header, settings, definitions, connections, takes.</summary>
        private List<FbxNode> Document(string? stackName)
        {
            var header = new FbxNode("FBXHeaderExtension");
            header.Add("FBXHeaderVersion", 1003);
            header.Add("FBXVersion", FbxBinary.Version74);
            header.Add("EncryptionType", 0);
            FbxNode stamp = header.Add("CreationTimeStamp");
            stamp.Add("Version", 1000);
            foreach ((string field, int value) in new[] { ("Year", 1970), ("Month", 1), ("Day", 1), ("Hour", 10), ("Minute", 0), ("Second", 0), ("Millisecond", 0) })
            {
                stamp.Add(field, value);
            }

            header.Add("Creator", "Angel9");
            FbxNode sceneInfo = header.Add("SceneInfo", "GlobalInfo\0\u0001SceneInfo", "UserData");
            sceneInfo.Add("Type", "UserData");
            sceneInfo.Add("Version", 100);
            FbxNode meta = sceneInfo.Add("MetaData");
            meta.Add("Version", 100);
            foreach (string field in new[] { "Title", "Subject", "Author", "Keywords", "Revision", "Comment" })
            {
                meta.Add(field, field == "Title" ? model.Name : string.Empty);
            }

            FbxNode infoProperties = sceneInfo.Add("Properties70");
            P(infoProperties, "Original|ApplicationVendor", "KString", string.Empty, string.Empty, "Angel9");
            P(infoProperties, "Original|ApplicationName", "KString", string.Empty, string.Empty, "Angel9");

            var settings = new FbxNode("GlobalSettings");
            settings.Add("Version", 1000);
            FbxNode globals = settings.Add("Properties70");
            P(globals, "UpAxis", "int", "Integer", string.Empty, 1);
            P(globals, "UpAxisSign", "int", "Integer", string.Empty, 1);
            P(globals, "FrontAxis", "int", "Integer", string.Empty, 2);
            P(globals, "FrontAxisSign", "int", "Integer", string.Empty, 1);
            P(globals, "CoordAxis", "int", "Integer", string.Empty, 0);
            P(globals, "CoordAxisSign", "int", "Integer", string.Empty, 1);
            P(globals, "OriginalUpAxis", "int", "Integer", string.Empty, 2);
            P(globals, "OriginalUpAxisSign", "int", "Integer", string.Empty, 1);
            P(globals, "UnitScaleFactor", "double", "Number", string.Empty, 100.0); // a unit is 100 cm
            P(globals, "OriginalUnitScaleFactor", "double", "Number", string.Empty, 100.0);
            P(globals, "AmbientColor", "ColorRGB", "Color", string.Empty, 0.0, 0.0, 0.0);
            P(globals, "DefaultCamera", "KString", string.Empty, string.Empty, "Producer Perspective");
            P(globals, "TimeMode", "enum", string.Empty, string.Empty, 6); // 30 frames a second
            P(globals, "TimeSpanStart", "KTime", "Time", string.Empty, 0L);
            P(globals, "TimeSpanStop", "KTime", "Time", string.Empty, stackName is null ? TicksPerSecond : _stop);
            P(globals, "CustomFrameRate", "double", "Number", string.Empty, (double)ModelExport.AnimationRate);

            var documents = new FbxNode("Documents");
            documents.Add("Count", 1);
            FbxNode document = documents.Add("Document", NewId(), "Scene", "Scene");
            FbxNode documentProperties = document.Add("Properties70");
            P(documentProperties, "SourceObject", "object", string.Empty, string.Empty);
            P(documentProperties, "ActiveAnimStackName", "KString", string.Empty, string.Empty, stackName ?? string.Empty);
            document.Add("RootNode", 0L);

            var definitions = new FbxNode("Definitions");
            definitions.Add("Version", 100);
            definitions.Add("Count", _counts.Values.Sum() + 1);
            FbxNode global = definitions.Add("ObjectType", "GlobalSettings");
            global.Add("Count", 1);
            foreach ((string type, int count) in _counts)
            {
                definitions.Add("ObjectType", type).Add("Count", count);
            }

            var takes = new FbxNode("Takes");
            takes.Add("Current", stackName ?? string.Empty);
            if (stackName is not null)
            {
                FbxNode take = takes.Add("Take", stackName);
                take.Add("FileName", stackName + ".tak");
                take.Add("LocalTime", 0L, _stop);
                take.Add("ReferenceTime", 0L, _stop);
            }

            return
            [
                header,
                new FbxNode("FileId", FileIdBytes()),
                new FbxNode("CreationTime", FbxBinary.CreationTime),
                new FbxNode("Creator", "Angel9"),
                settings,
                documents,
                new FbxNode("References"),
                definitions,
                _objects,
                _connections,
                takes,
            ];
        }

        private static byte[] FileIdBytes() => FbxBinary.FileId.ToArray();
    }
}
