using System.Numerics;
using Angel9.Core.Hashing;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;
using Angel9.Formats.Models.Fbx;

namespace Angel9.Tests;

/// <summary>Binary FBX: the record layout, and models written as FBX read back with Angel9's own reader.</summary>
public sealed class FbxTests
{
    private static FbxDocument WriteAndRead(Model model, ClipPose? clip = null)
    {
        using var stream = new MemoryStream();
        ModelExport.WriteFbx(model, stream, clip);
        byte[] bytes = stream.ToArray();
        Assert.True(FbxBinary.HasValidFooter(bytes), "footer");
        return FbxBinary.Read(bytes);
    }

    private static FbxNode Object(FbxDocument fbx, string type, string subclass) =>
        fbx.Node("Objects")!.Children.Single(o => o.Name == type && o.Value<string>(2) == subclass);

    private static string NameOf(FbxNode node) => node.Value<string>(1).Split('\0')[0];

    private static Dictionary<string, FbxNode> Properties(FbxNode node) =>
        node.Child("Properties70")!.ChildrenNamed("P").ToDictionary(p => p.Value<string>(0));

    private static Vector3 Vector(FbxNode p) => new((float)p.Value<double>(4), (float)p.Value<double>(5), (float)p.Value<double>(6));

    [Fact]
    public void Records_values_and_arrays_survive_a_round_trip()
    {
        var root = new FbxNode("Root", true, (short)-2, 7, 1.5f, 2.25, 1234567890123L, "text\0\u0001Class", new byte[] { 1, 2, 3 });
        root.Add("Ints", Enumerable.Range(0, 1000).ToArray()); // compressed
        root.Add("Small", new[] { 1, 2 }); // stored as is
        root.Add("Doubles", new[] { 0.5, -1.0 });
        root.Add("Floats", Enumerable.Range(0, 100).Select(i => i * 0.25f).ToArray());
        root.Add("Longs", new[] { long.MaxValue, -1L });
        root.Add("Flags", new[] { true, false, true });
        root.Add("Empty");
        root.Add("Nested").Add("Inner", "x");

        foreach (int version in new[] { FbxBinary.Version74, FbxBinary.Version75 })
        {
            using var stream = new MemoryStream();
            FbxBinary.Write(stream, [root, new FbxNode("Second", 1)], version);
            byte[] bytes = stream.ToArray();

            Assert.Equal("Kaydara FBX Binary  \0"u8.ToArray(), bytes[..21]);
            Assert.True(FbxBinary.HasValidFooter(bytes));
            FbxDocument read = FbxBinary.Read(bytes);
            Assert.Equal(version, read.Version);
            Assert.Equal(["Root", "Second"], read.Nodes.Select(n => n.Name));
            FbxNode back = read.Nodes[0];
            Assert.Equal([true, (short)-2, 7, 1.5f, 2.25, 1234567890123L, "text\0\u0001Class"], back.Properties.Take(7));
            Assert.Equal([1, 2, 3], back.Value<byte[]>(7));
            Assert.Equal(Enumerable.Range(0, 1000), back.ChildValue<int[]>("Ints"));
            Assert.Equal([1, 2], back.ChildValue<int[]>("Small"));
            Assert.Equal([0.5, -1.0], back.ChildValue<double[]>("Doubles"));
            Assert.Equal(24.75f, back.ChildValue<float[]>("Floats")[99]);
            Assert.Equal([long.MaxValue, -1L], back.ChildValue<long[]>("Longs"));
            Assert.Equal([true, false, true], back.ChildValue<bool[]>("Flags"));
            Assert.Empty(back.Child("Empty")!.Properties);
            Assert.Equal("x", back.Child("Nested")!.Child("Inner")!.Value<string>());
        }
    }

    [Fact]
    public void A_damaged_file_is_refused()
    {
        using var stream = new MemoryStream();
        FbxBinary.Write(stream, [new FbxNode("A", 1).Add(new FbxNode("B", "text"))]);
        byte[] bytes = stream.ToArray();

        Assert.Throws<InvalidDataException>(() => FbxBinary.Read(bytes.AsSpan(0, 40)));
        Assert.Throws<InvalidDataException>(() => FbxBinary.Read("glTF and more bytes than the header needs"u8));
        bytes[27] = 0xFF; // the first record's end now points past the file
        Assert.Throws<InvalidDataException>(() => FbxBinary.Read(bytes));
    }

    [Fact]
    public void Euler_angles_give_back_the_rotation()
    {
        var random = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            var q = Quaternion.Normalize(new Quaternion((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f));
            Quaternion back = FbxExport.FromEulerXyz(FbxExport.ToEulerXyz(q));
            Assert.True(MathF.Abs(Quaternion.Dot(q, back)) > 0.9999f, $"{q} came back as {back}");
        }

        // A quarter turn about X is (90, 0, 0); about Z then gimbal-free.
        Assert.Equal(90, FbxExport.ToEulerXyz(Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)).X, 3);
        Vector3 locked = FbxExport.ToEulerXyz(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        Assert.True(MathF.Abs(Quaternion.Dot(FbxExport.FromEulerXyz(locked), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2))) > 0.9999f);
    }

    [Fact]
    public void A_textured_model_has_its_geometry_material_and_picture()
    {
        var model = new Model(
            "box",
            [TestModels.Box(new(0, 0, 0), new(1, 2, 3))],
            [new ModelMaterial("paint", new TextureRef("paint_d"), TestModels.Solid(200, 10, 10), new TextureRef("paint_n"), TestModels.Solid(128, 128, 255))]);

        FbxDocument fbx = WriteAndRead(model);

        // Y-up, metres.
        Dictionary<string, FbxNode> settings = Properties(fbx.Node("GlobalSettings")!);
        Assert.Equal(1, settings["UpAxis"].Value<int>(4));
        Assert.Equal(100.0, settings["UnitScaleFactor"].Value<double>(4));
        Assert.Equal(FbxBinary.FileId.ToArray(), fbx.Node("FileId")!.Value<byte[]>());

        FbxNode geometry = Object(fbx, "Geometry", "Mesh");
        double[] vertices = geometry.ChildValue<double[]>("Vertices");
        Assert.Equal(8 * 3, vertices.Length);
        Assert.Equal([1.0, 3.0, -2.0], vertices.Skip(6 * 3).Take(3)); // (1, 2, 3) Z-up is (1, 3, -2) Y-up
        int[] polygons = geometry.ChildValue<int[]>("PolygonVertexIndex");
        Assert.Equal(36, polygons.Length);
        Assert.Equal([0, 2, ~1], polygons[..3]);
        Assert.All(polygons.Where((_, i) => i % 3 == 2), p => Assert.True(p < 0));

        FbxNode normals = geometry.Child("LayerElementNormal")!;
        Assert.Equal("ByVertice", normals.ChildValue<string>("MappingInformationType"));
        Assert.Equal(24, normals.ChildValue<double[]>("Normals").Length);
        FbxNode uv = geometry.Child("LayerElementUV")!;
        Assert.Equal(TestModels.Box(new(0, 0, 0), new(1, 2, 3)).Indices, uv.ChildValue<int[]>("UVIndex"));
        Assert.Equal(1 - TestModels.Box(new(0, 0, 0), new(1, 2, 3)).TexCoords![0].Y, uv.ChildValue<double[]>("UV")[1]); // v points up
        Assert.Equal(["LayerElementNormal", "LayerElementUV", "LayerElementMaterial"],
            geometry.Child("Layer")!.ChildrenNamed("LayerElement").Select(e => e.ChildValue<string>("Type")));

        // The mesh model holds the geometry and the material; the material has both textures.
        Dictionary<long, FbxNode> objects = fbx.Objects();
        var connections = fbx.Connections().ToList();
        long meshModel = Object(fbx, "Model", "Mesh").Value<long>();
        Assert.Contains(("OO", meshModel, 0L, (string?)null), connections);
        Assert.Contains(("OO", geometry.Value<long>(), meshModel, (string?)null), connections);
        FbxNode material = Object(fbx, "Material", string.Empty);
        Assert.Equal("paint", NameOf(material));
        Assert.Contains(("OO", material.Value<long>(), meshModel, (string?)null), connections);
        var textures = connections.Where(c => c.Kind == "OP" && c.Parent == material.Value<long>()).ToDictionary(c => c.Property!, c => objects[c.Child]);
        Assert.Equal(["DiffuseColor", "NormalMap"], textures.Keys.Order());
        Assert.Equal("paint_d.png", textures["DiffuseColor"].ChildValue<string>("RelativeFilename"));

        // Each texture's video carries the PNG.
        FbxNode video = objects[connections.Single(c => c.Parent == textures["DiffuseColor"].Value<long>()).Child];
        Assert.Equal("Video", video.Name);
        byte[] png = video.ChildValue<byte[]>("Content");
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);

        Dictionary<string, int> counts = fbx.Node("Definitions")!.ChildrenNamed("ObjectType").ToDictionary(t => t.Value<string>(), t => t.ChildValue<int>("Count"));
        Assert.Equal(1, counts["Geometry"]);
        Assert.Equal(2, counts["Texture"]);
        Assert.Equal(2, counts["Video"]);
    }

    [Fact]
    public void A_model_without_normals_coordinates_or_materials_still_writes()
    {
        var model = new Model("bare", [new ModelMesh("tri", [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2], colors: [0xFF0000FF, 0xFF00FF00, 0xFFFF0000])]);

        FbxDocument fbx = WriteAndRead(model);

        FbxNode geometry = Object(fbx, "Geometry", "Mesh");
        Assert.Null(geometry.Child("LayerElementNormal"));
        Assert.Null(geometry.Child("LayerElementMaterial"));
        double[] colours = geometry.Child("LayerElementColor")!.ChildValue<double[]>("Colors");
        Assert.Equal([1.0, 0.0, 0.0, 1.0], colours[..4]); // red in the low byte
        Assert.Empty(fbx.Node("Objects")!.ChildrenNamed("Material"));
    }

    [Fact]
    public void A_skinned_model_has_bones_clusters_a_bind_pose_and_its_clip()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([0, 1, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], [200, 55, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0], 4, [Joaat.HashName("root"), Joaat.HashName("arm")]);
        var model = new Model("arm", [new ModelMesh("m", [new(0, 0, 0), new(1, 0, 2), new(0, 1, 2)], [0, 1, 2], skin: skin)], skeleton: skeleton);
        ClipPose clip = SkinningTests.OneSecondClip(skeleton);

        FbxDocument fbx = WriteAndRead(model, clip);

        Dictionary<long, FbxNode> objects = fbx.Objects();
        var connections = fbx.Connections().ToList();
        FbxNode[] limbs = [.. fbx.Node("Objects")!.ChildrenNamed("Model").Where(m => m.Value<string>(2) == "LimbNode")];
        Assert.Equal(["root", "arm"], limbs.Select(NameOf));
        long root = limbs[0].Value<long>(), arm = limbs[1].Value<long>();
        Assert.Contains(("OO", root, 0L, (string?)null), connections);
        Assert.Contains(("OO", arm, root, (string?)null), connections);
        Assert.Equal(new Vector3(0, 1, 0), Vector(Properties(limbs[1])["Lcl Translation"])); // (0, 0, 1) up becomes Y

        // One cluster per bone; every vertex's weights sum to 1.
        FbxNode skinNode = Object(fbx, "Deformer", "Skin");
        Assert.Contains(("OO", skinNode.Value<long>(), Object(fbx, "Geometry", "Mesh").Value<long>(), (string?)null), connections);
        FbxNode[] clusters = [.. connections.Where(c => c.Parent == skinNode.Value<long>()).Select(c => objects[c.Child])];
        Assert.Equal(2, clusters.Length);
        var sums = new double[3];
        foreach (FbxNode cluster in clusters)
        {
            int[] indexes = cluster.ChildValue<int[]>("Indexes");
            double[] weights = cluster.ChildValue<double[]>("Weights");
            Assert.Equal(indexes.Length, weights.Length);
            for (int i = 0; i < indexes.Length; i++)
            {
                sums[indexes[i]] += weights[i];
            }

            // The link is the bone; Transform and TransformLink undo each other (the mesh sits at the origin).
            long bone = connections.Single(c => c.Parent == cluster.Value<long>()).Child;
            Assert.Contains(bone, new[] { root, arm });
            Matrix4x4 link = Matrix(cluster.ChildValue<double[]>("TransformLink"));
            Matrix4x4 transform = Matrix(cluster.ChildValue<double[]>("Transform"));
            Assert.True(Near(transform * link, Matrix4x4.Identity));
            if (bone == arm)
            {
                Assert.Equal(new Vector3(0, 1, 0), link.Translation);
            }
        }

        Assert.All(sums, s => Assert.Equal(1.0, s, 6));
        Assert.Equal(200 / 255.0, clusters.First(c => NameOf(c) == "root").ChildValue<double[]>("Weights")[0], 6);
        FbxNode pose = Object(fbx, "Pose", "BindPose");
        Assert.Equal(3, pose.ChildValue<int>("NbPoseNodes"));

        // The clip: a stack, a layer and the arm's rotation, a quarter turn about X by the end.
        FbxNode stack = Object(fbx, "AnimationStack", string.Empty);
        Assert.Equal("lift", NameOf(stack));
        Assert.Equal(FbxExport.TicksPerSecond, Properties(stack)["LocalStop"].Value<long>(4));
        FbxNode curveNode = objects[connections.Single(c => c.Kind == "OP" && c.Parent == arm && c.Property == "Lcl Rotation").Child];
        var curves = connections.Where(c => c.Kind == "OP" && c.Parent == curveNode.Value<long>()).ToDictionary(c => c.Property!, c => objects[c.Child]);
        Assert.Equal(["d|X", "d|Y", "d|Z"], curves.Keys.Order());
        long[] times = curves["d|X"].ChildValue<long[]>("KeyTime");
        Assert.Equal(ModelExport.AnimationRate + 1, times.Length);
        Assert.Equal(FbxExport.TicksPerSecond, times[^1]);
        float[] x = curves["d|X"].ChildValue<float[]>("KeyValueFloat");
        Assert.Equal(0, x[0], 2);
        Assert.Equal(90, x[^1], 1);
        Assert.DoesNotContain(connections, c => c.Kind == "OP" && c.Parent == root); // the root does not move
        Assert.Equal("lift", fbx.Node("Takes")!.ChildValue<string>("Current"));
    }

    [Fact]
    public void A_clip_for_another_skeleton_is_refused()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([0, 0, 0, 0], [255, 0, 0, 0], 4, [Joaat.HashName("root")]);
        var model = new Model("one", [new ModelMesh("m", [Vector3.Zero], [], skin: skin)], skeleton: skeleton);

        Assert.Throws<ArgumentException>(() => ModelExport.WriteFbx(model, new MemoryStream(), SkinningTests.OneSecondClip(AnimationTests.TwoBoneSkeleton())));
    }

    private static Matrix4x4 Matrix(double[] v) => new(
        (float)v[0], (float)v[1], (float)v[2], (float)v[3], (float)v[4], (float)v[5], (float)v[6], (float)v[7],
        (float)v[8], (float)v[9], (float)v[10], (float)v[11], (float)v[12], (float)v[13], (float)v[14], (float)v[15]);

    private static bool Near(Matrix4x4 a, Matrix4x4 b)
    {
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                if (MathF.Abs(a[r, c] - b[r, c]) > 1e-4f)
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>Batch exports write a texture many models share once, and the models refer to it.</summary>
public sealed class SharedTextureTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-shared-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Model Box(string name, Vector3 at) => new(
        name,
        [TestModels.Box(at, at + Vector3.One)],
        [new ModelMaterial("paint", new TextureRef("brick_d", AssetKey: 0x1234), TestModels.Solid(200, 10, 10), new TextureRef("brick_n"), TestModels.Solid(128, 128, 255))]);

    [Fact]
    public void Two_models_with_one_texture_write_one_file_each_format_refers_to()
    {
        var shared = new Angel9.Formats.Export.SharedTextures(Path.Combine(_directory, "textures"));
        string models = Path.Combine(_directory, "models");
        Directory.CreateDirectory(models);

        TextureFiles a = shared.For(Box("a", Vector3.Zero), models);
        TextureFiles b = shared.For(Box("b", Vector3.One), models);

        Assert.Equal(a.Diffuse, b.Diffuse);
        Assert.Equal(a.Normal, b.Normal);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_directory, "textures")).Length); // the colour map and the normal map
        Assert.StartsWith("../textures/brick_d_", a.DiffuseOf(0), StringComparison.Ordinal);
        Assert.EndsWith("_normal.png", a.NormalOf(0), StringComparison.Ordinal);

        using var fbx = new MemoryStream();
        ModelExport.WriteFbx(Box("a", Vector3.Zero), fbx, textures: a);
        FbxDocument read = FbxBinary.Read(fbx.ToArray());
        Assert.All(read.Node("Objects")!.ChildrenNamed("Video"), v => Assert.Null(v.Child("Content")));
        Assert.Contains(read.Node("Objects")!.ChildrenNamed("Texture"), t => t.ChildValue<string>("RelativeFilename") == a.DiffuseOf(0));

        using var glb = new MemoryStream();
        ModelExport.WriteGlb(Box("a", Vector3.Zero), glb, textures: a);
        byte[] bytes = glb.ToArray();
        int jsonLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        using var json = System.Text.Json.JsonDocument.Parse(bytes.AsMemory(20, jsonLength));
        Assert.Equal(a.DiffuseOf(0), json.RootElement.GetProperty("images")[0].GetProperty("uri").GetString());
        Assert.False(json.RootElement.GetProperty("images")[0].TryGetProperty("bufferView", out _));

        string obj = Path.Combine(models, "a.obj");
        IReadOnlyList<string> written = ModelExport.WriteObj(Box("a", Vector3.Zero), obj, a);
        Assert.Equal(2, written.Count); // the OBJ and the MTL, no PNG
        Assert.Contains($"map_Kd {a.DiffuseOf(0)}", File.ReadAllLines(Path.Combine(models, "a.mtl")));
    }

    [Fact]
    public void A_later_run_finds_the_files_an_earlier_one_wrote()
    {
        string folder = Path.Combine(_directory, "textures");
        TextureFiles first = new Angel9.Formats.Export.SharedTextures(folder).For(Box("a", Vector3.Zero), _directory);
        DateTime written = File.GetLastWriteTimeUtc(Directory.GetFiles(folder)[0]);

        // A new run (after a restart) maps the same texture to the same file and leaves it as it is.
        var again = new Angel9.Formats.Export.SharedTextures(folder);
        TextureFiles second = again.For(Box("b", Vector3.One), _directory);
        Assert.Equal(first.Diffuse, second.Diffuse);
        Assert.Equal(first.Normal, second.Normal);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Directory.GetFiles(folder)[0]));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }
}
