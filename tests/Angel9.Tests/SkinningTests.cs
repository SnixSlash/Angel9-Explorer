using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.Tests;

/// <summary>Skeletons, stored normals, skinning, the bones overlay and skinned, animated GLB.</summary>
[Collection(TestGpu.Collection)]
public sealed class SkinningTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-skin-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly SyntheticBone[] Arm =
    [
        new("SKEL_ROOT", -1, Quaternion.Identity, Vector3.Zero),
        new("SKEL_Spine", 0, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f), new Vector3(0, 0, 1)),
        new("SKEL_L_Arm", 1, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.5f), new Vector3(0.5f, 0, 0.5f)),
    ];

    private static Model Decode(SyntheticDrawable drawable)
    {
        (byte[] system, byte[] graphics) = ModelTestData.Drawable(drawable);
        ModelResource resource = ModelResource.TryRead(new ResourceData(system, graphics))!;
        return resource.Decode(resource.Drawables[0], 0, NameDictionary.Empty, TilingRules.Default, ModelResource.TexturesUndecoded);
    }

    /// <summary>A triangle skinned with full weight to one palette entry per corner.</summary>
    private static SyntheticGeometry Skinned(ushort[] joints, int influences = 4, bool shortJoints = false)
    {
        SyntheticGeometry triangle = ModelTestData.Triangle();
        var weights = new byte[3 * influences];
        for (int v = 0; v < 3; v++)
        {
            weights[v * influences] = 255;
        }

        return triangle with { Joints = joints, Weights = weights, Influences = influences, ShortJoints = shortJoints };
    }

    [Fact]
    public void A_skeleton_reads_names_parents_rest_poses_and_inverse_binds()
    {
        Model model = Decode(new SyntheticDrawable("arm", [ModelTestData.One(ModelTestData.Triangle())]) { Skeleton = Arm });
        Skeleton skeleton = model.Skeleton!;

        Assert.Equal(["SKEL_ROOT", "SKEL_Spine", "SKEL_L_Arm"], skeleton.Bones.Select(b => b.Name));
        Assert.Equal([-1, 0, 1], skeleton.Bones.Select(b => b.Parent));
        Assert.Equal(Joaat.HashName("skel_l_arm"), skeleton.Bones[2].Hash);
        Assert.Equal(2, skeleton.IndexOf("SKEL_L_ARM"));
        Assert.Equal(-1, skeleton.IndexOf("SKEL_R_Arm"));
        Assert.Equal(0x8A44B8C1u, skeleton.Signature);

        // The stored inverse binds undo the rest pose worked out from the bones.
        Matrix4x4[] rest = ModelTestData.RestGlobals(Arm);
        for (int b = 0; b < 3; b++)
        {
            Assert.True(Near(skeleton.BindMatrices[b], rest[b]), $"bone {b} rest");
            Assert.True(Near(skeleton.InverseBindMatrices[b] * rest[b], Matrix4x4.Identity), $"bone {b} inverse");
        }

        // At rest every skin matrix is the identity.
        var skin = new Matrix4x4[3];
        skeleton.SkinMatrices(skeleton.GlobalTransforms(skeleton.RestPose()), skin);
        Assert.All(skin, m => Assert.True(Near(m, Matrix4x4.Identity)));
    }

    [Fact]
    public void Stored_inverse_binds_are_used_as_they_are()
    {
        Matrix4x4 odd = Matrix4x4.CreateTranslation(1, 2, 3);
        Model model = Decode(new SyntheticDrawable("odd", [ModelTestData.One(ModelTestData.Triangle())]) { Skeleton = Arm, InverseBind = [Matrix4x4.Identity, odd, Matrix4x4.Identity] });
        Assert.Equal(odd, model.Skeleton!.InverseBindMatrices[1]);
    }

    [Fact]
    public void Stored_normals_are_read_from_their_octahedral_encoding()
    {
        Vector3[] normals = [Vector3.Normalize(new Vector3(1, 2, 3)), Vector3.Normalize(new Vector3(-1, 0.2f, -3)), Vector3.Normalize(new Vector3(0.1f, -1, -0.2f))];
        Model model = Decode(new SyntheticDrawable("lit", [ModelTestData.One(ModelTestData.Triangle() with { Normals = normals })]));

        Vector3[] read = model.Meshes[0].Normals!;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(1f, read[i].Length(), 4);
            Assert.True(Vector3.Dot(read[i], normals[i]) > 0.9995f, $"normal {i}: {read[i]} vs {normals[i]}");
        }
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(4, true)]
    public void Blend_indices_and_weights_are_read_into_a_skin_named_by_the_palette(int influences, bool shortJoints)
    {
        uint[] palette = [Joaat.HashName("skel_l_arm"), Joaat.HashName("skel_root"), Joaat.HashName("skel_spine")];
        palette = [.. palette.Order()];
        var joints = new ushort[3 * influences];
        joints[0] = 0;
        joints[influences] = 1;
        joints[2 * influences] = 2;
        Model model = Decode(new SyntheticDrawable("skinned", [[new SyntheticModel([Skinned(joints, influences, shortJoints)]) { Palette = palette }]]) { Skeleton = Arm });

        MeshSkin skin = model.Meshes[0].Skin!;
        Assert.Equal(influences, skin.Influences);
        Assert.Equal(palette, skin.Palette);
        Assert.Equal(255, skin.Weights[influences]);
        Assert.Equal([0, 1, 2], Enumerable.Range(0, 3).Select(v => (int)skin.Joints[v * influences]));
        Assert.Equal(palette.Select(model.Skeleton!.IndexOf), skin.Bind(model.Skeleton));
        Assert.True(model.IsSkinned);
    }

    [Fact]
    public void Without_a_palette_the_indices_count_the_drawables_own_bones()
    {
        // As weapons store it (no pointer), and as vehicles do (a bit set, not names).
        foreach (SyntheticModel model in new[] { new SyntheticModel([Skinned([2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0])]), new SyntheticModel([Skinned([2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0])]) { BitSetBones = 3 } })
        {
            Model decoded = Decode(new SyntheticDrawable("weapon", [[model]]) { Skeleton = Arm });
            Assert.Equal(decoded.Skeleton!.Bones.Select(b => b.Hash), decoded.Meshes[0].Skin!.Palette);
        }
    }

    [Fact]
    public void Indices_with_no_palette_and_no_skeleton_leave_the_mesh_unskinned_and_say_so()
    {
        Model model = Decode(new SyntheticDrawable("lost", [ModelTestData.One(Skinned([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]))]));
        Assert.Null(model.Meshes[0].Skin);
        Assert.Contains(model.Notes, n => n.Contains("name no palette", StringComparison.Ordinal));
    }

    [Fact]
    public void A_bone_the_skeleton_lacks_follows_the_bone_nearest_its_vertices()
    {
        Skeleton skeleton = new Skeleton([.. Arm.Select((b, i) => new SkeletonBone(i, b.Name, Joaat.HashName(b.Name), 0, b.Parent, b.Rotation, b.Translation, Vector3.One))]);
        var skin = new MeshSkin([0, 0, 0, 0], [255, 0, 0, 0], 4, [Joaat.HashName("cloth_helper")]);
        int[] map = skin.Bind(skeleton, [skeleton.BindMatrices[2].Translation + new Vector3(0.01f, 0, 0)], out int guessed);
        Assert.Equal([2], map);
        Assert.Equal(1, guessed);
    }

    [Fact]
    public void Merging_keeps_a_parts_own_bones_in_place_under_the_body()
    {
        Skeleton body = AnimationTests.TwoBoneSkeleton();
        Skeleton part = new(
        [
            new SkeletonBone(0, "arm", Joaat.HashName("arm"), 0, -1, Quaternion.Identity, new Vector3(0, 0, 1), Vector3.One),
            new SkeletonBone(1, "sleeve", Joaat.HashName("sleeve"), 0, 0, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f), new Vector3(0.2f, 0, 0), Vector3.One),
        ]);

        Skeleton merged = body.Merge(part);

        Assert.Equal(3, merged.Count);
        Assert.Equal(1, merged.Bones[2].Parent); // under the body's "arm"
        Assert.True(Near(merged.BindMatrices[2], part.BindMatrices[1]));
        Assert.Same(body, body.Merge(body));
    }

    [Fact]
    public void The_finder_takes_the_fragment_named_like_the_part_and_merges_its_bones()
    {
        uint[] palette = [.. new[] { "SKEL_ROOT", "SKEL_Spine", "SKEL_L_Arm" }.Select(n => Joaat.HashName(n)).Order()];
        (byte[] System, byte[] Graphics) body = ModelTestData.Fragment("crm_dog_test_m_00", [new SyntheticDrawable(null, [ModelTestData.One(ModelTestData.Triangle())]) { Skeleton = Arm }]);
        (byte[] System, byte[] Graphics) other = ModelTestData.Fragment("crm_cat_test_m_00", [new SyntheticDrawable(null, [ModelTestData.One(ModelTestData.Triangle())]) { Bones = 2 }]);
        (byte[] System, byte[] Graphics) part = ModelTestData.Dictionary([(Joaat.HashName("crm_dog_test_m_00_body_00"), new SyntheticDrawable("crm_dog_test_m_00_body_00", [[new SyntheticModel([Skinned([0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0])]) { Palette = palette }]]))]);
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive([other, body, part]);
        string path = Path.Combine(_directory, "parts.rpf");
        File.WriteAllBytes(path, bytes);
        using var source = new FileByteSource(path);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new Angel9.Formats.Naming.ContentNamer());
        ArchiveEntry partEntry = index.Entries.Single(e => e.Offset == offsets[2]);
        ModelResource resource = ModelResource.TryRead(ResourceAssembler.Assemble(source, index, partEntry))!;
        Model model = resource.Decode(resource.Drawables[0], 0, NameDictionary.Empty, TilingRules.Default, ModelResource.TexturesUndecoded);
        Assert.False(SkeletonFinder.HasWhatItNeeds(model));

        FoundSkeleton found = SkeletonFinder.Find(source, index, partEntry.Label ?? "crm_dog_test_m_00_body_00", model)!;

        Assert.Equal(offsets[1], found.EntryOffset);
        Assert.Equal((3, 3), (found.Covered, found.Wanted));
        Assert.True(SkeletonFinder.HasWhatItNeeds(model.WithSkeleton(found.Skeleton)));
    }

    [Fact]
    public void A_parts_body_code_names_the_body_it_is_made_for()
    {
        Assert.Equal(["malebody"], SkeletonFinder.BodyWords("feet_mr1_000_nude_cull"));
        Assert.Equal(["femalebb"], SkeletonFinder.BodyWords("tshirt_fb1_000"));
        Assert.Equal(["kidbody"], SkeletonFinder.BodyWords("hoodie_mk1_002"));
        Assert.Empty(SkeletonFinder.BodyWords("crm_dog_poodlestandard_f_00"));
    }

    [Fact]
    public void Skinning_moves_vertices_with_their_bones_and_blends_their_weights()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        uint[] palette = [Joaat.HashName("root"), Joaat.HashName("arm")];
        // Vertex 0 follows the root, 1 the arm, 2 half and half.
        var skin = new MeshSkin([0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0], [255, 0, 0, 0, 255, 0, 0, 0, 128, 127, 0, 0], 4, palette);
        var mesh = new ModelMesh("m", [new(1, 0, 0), new(1, 0, 2), new(0, 1, 2)], [0, 1, 2], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], skin: skin);
        var model = new Model("m", [mesh], skeleton: skeleton);
        MeshData data = ModelMeshes.Build(model);
        MeshSkinner skinner = MeshSkinner.Create(model, data)!;

        // Turn the arm a quarter about X at its joint (0, 0, 1).
        BonePose[] pose = skeleton.RestPose();
        pose[1].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        var skinMatrices = new Matrix4x4[2];
        skeleton.SkinMatrices(skeleton.GlobalTransforms(pose), skinMatrices);
        var output = new MeshVertex[3];
        skinner.Apply(skinMatrices, output);

        Assert.Equal(0, skinner.Unbound);
        Assert.True(Vector3.Distance(output[0].Position, new Vector3(1, 0, 0)) < 1e-5f);
        Assert.True(Vector3.Distance(output[1].Position, new Vector3(1, -1, 1)) < 1e-5f, output[1].Position.ToString()); // +90° about X takes Z to -Y
        Assert.True(Vector3.Distance(output[1].Normal, new Vector3(0, -1, 0)) < 1e-5f, output[1].Normal.ToString());
        Vector3 halfway = Vector3.Lerp(new Vector3(0, 1, 2), new Vector3(0, -1, 2), 127 / 255f);
        Assert.True(Vector3.Distance(output[2].Position, halfway) < 1e-3f, output[2].Position.ToString());
    }

    [Fact]
    public void A_vertex_with_no_weight_follows_its_first_joint()
    {
        // A mesh on one bone that stores no weights (the eye caps on BM_Head): it must move with
        // that bone, not stay where it was while the body walks on.
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], new byte[12], 4, [Joaat.HashName("root"), Joaat.HashName("arm")]);
        var mesh = new ModelMesh("cap", [new(1, 0, 2), new(0, 1, 2), new(0, 0, 3)], [0, 1, 2], skin: skin);
        var model = new Model("cap", [mesh], skeleton: skeleton);
        MeshSkinner skinner = MeshSkinner.Create(model, ModelMeshes.Build(model))!;

        BonePose[] pose = skeleton.RestPose();
        pose[1].Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        var skinMatrices = new Matrix4x4[2];
        skeleton.SkinMatrices(skeleton.GlobalTransforms(pose), skinMatrices);
        var output = new MeshVertex[3];
        skinner.Apply(skinMatrices, output);

        Assert.True(Vector3.Distance(output[0].Position, new Vector3(1, -1, 1)) < 1e-5f, output[0].Position.ToString()); // turned with the arm
    }

    [Fact]
    public void The_animator_skins_into_the_scene_and_draws_bones_only_when_asked()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], [255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0], 4, [Joaat.HashName("root"), Joaat.HashName("arm")]);
        var model = new Model("m", [new ModelMesh("m", [new(0, 0, 1), new(1, 0, 2), new(0, 1, 2)], [0, 1, 2], skin: skin)], skeleton: skeleton);
        MeshData mesh = ModelMeshes.Build(model);
        RenderScene scene = RenderScene.ForModel(model, mesh);
        var player = new AnimationPlayer();
        var animator = new ModelAnimator(scene, 0, model, mesh, player);
        var updates = new List<(int, MeshVertex[])>();

        Assert.True(animator.OnFrame(0.016));
        Assert.True(scene.TakeVertexUpdates(updates));
        Assert.Empty(scene.Lines);
        Assert.False(animator.OnFrame(0.016)); // nothing changed, nothing to do

        int version = scene.LinesVersion;
        player.ShowBones = true;
        player.SelectedBone = 1;
        Assert.True(animator.OnFrame(0.016));
        Assert.NotEmpty(scene.Lines);
        Assert.Contains(scene.Lines, l => l.Color == SkeletonLines.SelectedColor);
        Assert.NotEqual(version, scene.LinesVersion);

        player.ShowBones = false;
        animator.OnFrame(0.016);
        Assert.Empty(scene.Lines);
    }

    [Fact]
    public void The_player_loops_or_stops_at_the_end()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        ClipPose clip = OneSecondClip(skeleton);
        var player = new AnimationPlayer { Clip = clip, Speed = 2 };
        player.IsPlaying = true;
        bool ended = false;
        player.Advanced += (_, end) => ended |= end;

        player.Advance(0.2); // 0.4 s in at double speed
        Assert.Equal(0.4, player.Time, 3);
        player.Advance(0.25);
        player.Advance(0.1); // 1.1 s: wraps
        Assert.Equal(0.1, player.Time, 3);
        Assert.False(ended);

        player.Loop = false;
        player.Advance(0.25);
        player.Advance(0.25);
        Assert.Equal(1.0, player.Time, 3);
        Assert.False(player.IsPlaying);
        Assert.True(ended);

        player.IsPlaying = true; // plays again from the start
        Assert.Equal(0, player.Time);
    }

    [Fact]
    public void A_skinned_model_exports_with_joints_and_its_clip_as_an_animation()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([0, 1, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], [200, 55, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0], 4, [Joaat.HashName("root"), Joaat.HashName("arm")]);
        var model = new Model("arm", [new ModelMesh("m", [new(0, 0, 0), new(1, 0, 2), new(0, 1, 2)], [0, 1, 2], skin: skin)], skeleton: skeleton);
        ClipPose clip = OneSecondClip(skeleton);
        using var stream = new MemoryStream();

        ModelExport.WriteGlb(model, stream, clip);

        byte[] glb = stream.ToArray();
        Assert.Equal(0x46546C67u, BinaryPrimitives.ReadUInt32LittleEndian(glb));
        int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        using JsonDocument json = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
        JsonElement root = json.RootElement;
        JsonElement nodes = root.GetProperty("nodes");
        Assert.Equal(3, nodes.GetArrayLength()); // the mesh and two joints
        Assert.Equal(0, nodes[0].GetProperty("skin").GetInt32());
        Assert.Equal("arm", nodes[2].GetProperty("name").GetString());
        Assert.Equal([2], nodes[1].GetProperty("children").EnumerateArray().Select(c => c.GetInt32()));
        JsonElement skinJson = root.GetProperty("skins")[0];
        Assert.Equal([1, 2], skinJson.GetProperty("joints").EnumerateArray().Select(j => j.GetInt32()));
        JsonElement accessors = root.GetProperty("accessors");
        Assert.Equal(2, accessors[skinJson.GetProperty("inverseBindMatrices").GetInt32()].GetProperty("count").GetInt32());
        JsonElement attributes = root.GetProperty("meshes")[0].GetProperty("primitives")[0].GetProperty("attributes");
        Assert.True(attributes.TryGetProperty("JOINTS_0", out _));
        Assert.True(attributes.TryGetProperty("WEIGHTS_0", out _));
        JsonElement animation = root.GetProperty("animations")[0];
        Assert.Equal("lift", animation.GetProperty("name").GetString());
        JsonElement channel = Assert.Single(animation.GetProperty("channels").EnumerateArray());
        Assert.Equal(2, channel.GetProperty("target").GetProperty("node").GetInt32());
        Assert.Equal("rotation", channel.GetProperty("target").GetProperty("path").GetString());
        JsonElement times = accessors[animation.GetProperty("samplers")[0].GetProperty("input").GetInt32()];
        Assert.Equal(ModelExport.AnimationRate + 1, times.GetProperty("count").GetInt32());
        Assert.Equal(1f, times.GetProperty("max")[0].GetSingle(), 4);
    }

    [Fact]
    public void Root_motion_exports_as_a_mover_node_above_the_joints()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([0, 1, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], [200, 55, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0], 4, [Joaat.HashName("root"), Joaat.HashName("arm")]);
        var model = new Model("arm", [new ModelMesh("m", [new(0, 0, 0), new(1, 0, 2), new(0, 1, 2)], [0, 1, 2], skin: skin)], skeleton: skeleton);
        ClipPose clip = OneSecondClip(skeleton, walk: 5);
        Assert.True(clip.HasRootMotion);

        using var inPlace = new MemoryStream();
        ModelExport.WriteGlb(model, inPlace, clip, rootMotion: false);
        using var moving = new MemoryStream();
        ModelExport.WriteGlb(model, moving, clip, rootMotion: true);

        (JsonDocument still, _) = ReadGlb(inPlace.ToArray());
        Assert.Equal(3, still.RootElement.GetProperty("nodes").GetArrayLength()); // no mover: as before
        (JsonDocument json, byte[] binary) = ReadGlb(moving.ToArray());
        JsonElement root = json.RootElement;
        JsonElement nodes = root.GetProperty("nodes");
        Assert.Equal(4, nodes.GetArrayLength()); // the mesh, two joints and the mover
        Assert.Equal("mover", nodes[3].GetProperty("name").GetString());
        Assert.Equal([1], nodes[3].GetProperty("children").EnumerateArray().Select(c => c.GetInt32()));
        Assert.Equal([0, 3], root.GetProperty("scenes")[0].GetProperty("nodes").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal(3, root.GetProperty("skins")[0].GetProperty("skeleton").GetInt32());

        JsonElement animation = root.GetProperty("animations")[0];
        var targets = animation.GetProperty("channels").EnumerateArray()
            .Select(c => (Node: c.GetProperty("target").GetProperty("node").GetInt32(), Path: c.GetProperty("target").GetProperty("path").GetString()))
            .ToArray();
        Assert.Equal([(2, "rotation"), (3, "translation"), (3, "rotation")], targets);

        // The mover starts where the clip starts and ends 5 along x (x stays x in Y-up).
        int sampler = animation.GetProperty("channels")[1].GetProperty("sampler").GetInt32();
        JsonElement accessors = root.GetProperty("accessors");
        JsonElement output = accessors[animation.GetProperty("samplers")[sampler].GetProperty("output").GetInt32()];
        JsonElement view = root.GetProperty("bufferViews")[output.GetProperty("bufferView").GetInt32()];
        int start = view.TryGetProperty("byteOffset", out JsonElement offset) ? offset.GetInt32() : 0;
        int count = output.GetProperty("count").GetInt32();
        Vector3 At(int frame) => new(
            BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(start + (frame * 12))),
            BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(start + (frame * 12) + 4)),
            BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(start + (frame * 12) + 8)));
        Assert.True(Vector3.Distance(Vector3.Zero, At(0)) < 1e-4f);
        Assert.True(Vector3.Distance(new Vector3(2.5f, 0, 0), At(count / 2)) < 0.1f);
        Assert.True(Vector3.Distance(new Vector3(5, 0, 0), At(count - 1)) < 1e-3f);
        still.Dispose();
        json.Dispose();
    }

    private static (JsonDocument Json, byte[] Binary) ReadGlb(byte[] glb)
    {
        int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        int binaryAt = 20 + jsonLength;
        int binaryLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(binaryAt));
        return (JsonDocument.Parse(glb.AsMemory(20, jsonLength)), glb.AsSpan(binaryAt + 8, binaryLength).ToArray());
    }

    [Fact]
    public void A_clip_bound_to_another_skeleton_is_refused_for_export()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var model = new Model("m", [new ModelMesh("m", [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2], skin: new MeshSkin([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], [255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0], 4, [Joaat.HashName("root")]))], skeleton: skeleton);
        Assert.Throws<ArgumentException>(() => ModelExport.WriteGlb(model, Stream.Null, OneSecondClip(AnimationTests.TwoBoneSkeleton())));
    }

    [Fact]
    public void Rotations_and_bind_matrices_turn_to_y_up_with_the_positions()
    {
        Quaternion q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 0.8f);
        Vector3 p = new(0.3f, -2, 5);
        Vector3 turnedThenUp = ModelExport.ToYUp(Vector3.Transform(p, q));
        Vector3 upThenTurned = Vector3.Transform(ModelExport.ToYUp(p), ModelExport.ToYUp(q));
        Assert.True(Vector3.Distance(turnedThenUp, upThenTurned) < 1e-5f);

        Matrix4x4 m = Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(1, 2, 3);
        Assert.True(Vector3.Distance(ModelExport.ToYUp(Vector3.Transform(p, m)), Vector3.Transform(ModelExport.ToYUp(p), ModelExport.ToYUp(m))) < 1e-5f);
    }

    [Fact]
    public void Scene_vertex_updates_and_lines_are_handed_over_once()
    {
        var scene = new RenderScene("lines");
        scene.UpdateVertices(0, [new MeshVertex(Vector3.One, Vector3.UnitZ, Vector2.Zero, 0)]);
        scene.UpdateVertices(0, [new MeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, 0)]);
        var taken = new List<(int Archetype, MeshVertex[] Vertices)>();

        Assert.True(scene.TakeVertexUpdates(taken));
        Assert.Equal(Vector3.Zero, Assert.Single(taken).Vertices[0].Position); // the newest only
        Assert.False(scene.TakeVertexUpdates(taken));

        int version = scene.LinesVersion;
        scene.Lines = [new LineVertex(Vector3.Zero, 1), new LineVertex(Vector3.One, 1)];
        Assert.Equal(version + 1, scene.LinesVersion);
        Assert.Equal(2, scene.Lines.Length);
    }

    [Fact]
    public void Overlay_lines_are_drawn_over_the_model_on_the_gpu()
    {
        GpuDevice device = TestGpu.Require();
        {
            using var renderer = new SceneRenderer(device);
            var scene = new RenderScene("box and line");
            int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-1), new Vector3(1)), new MaterialDesc("grey"))));
            scene.AddInstance(box, Matrix4x4.Identity);
            // A pure green line through the middle, behind the box's front face.
            scene.Lines = [new LineVertex(new Vector3(-0.8f, 0, 0), 0xFF00FF00), new LineVertex(new Vector3(0.8f, 0, 0), 0xFF00FF00)];
            renderer.SetScene(scene);
            CameraView view = CameraView.LookAt(new Vector3(0, -4, 0), Vector3.Zero, 0.8f, 1, 0.05f);

            byte[] image = renderer.RenderToImage(128, 128, view, RenderSettings.Default with { Samples = 1 }, out FrameStats stats);

            // A one-pixel line through the middle lands on row 63 or 64.
            Assert.Contains(Enumerable.Range(60, 8), y => (image[(((y * 128) + 64) * 4)], image[(((y * 128) + 64) * 4) + 1], image[(((y * 128) + 64) * 4) + 2]) == (0, 255, 0));
            Assert.Equal(2, stats.DrawCalls); // the box and the lines
            Assert.Empty(device!.TakeErrors());
        }
    }

    [Fact]
    public void Layout_settings_are_kept_clamped_and_read_back()
    {
        string file = Path.Combine(_directory, "ui.json");
        var settings = new UiSettings { ListShare = 5, ModelSideWidth = 400, PreviewExpanded = true };
        Assert.Equal(0.9, settings.ListShare);
        Assert.True(settings.Save(file));

        UiSettings read = UiSettings.Load(file);
        Assert.Equal((0.9, 400.0, true), (read.ListShare, read.ModelSideWidth, read.PreviewExpanded));

        File.WriteAllText(file, "{ not json");
        Assert.Equal(UiSettings.DefaultListShare, UiSettings.Load(file).ListShare);
        Assert.Equal(UiSettings.DefaultListShare, UiSettings.Load(Path.Combine(_directory, "missing.json")).ListShare);
    }

    [Fact]
    public void A_relabelled_entry_is_a_clip_dictionary_in_the_animations_category()
    {
        var entry = new ArchiveEntry("0000001000.rsc", FileKind.Resource, [new EntryChunk(0x1000, 100, 400)]);
        ArchiveEntry clips = entry.Relabel("gameplay@walk", ContentKind.ClipDictionary);

        Assert.Equal(EntryCategory.Resources, entry.Category);
        Assert.Equal(EntryCategory.Animations, clips.Category);
        Assert.Equal("Clip dictionary", clips.TypeName);
        Assert.Equal("gameplay@walk.rsc", clips.DisplayName);
        Assert.Equal((entry.Offset, entry.DecodedSize), (clips.Offset, clips.DecodedSize));
        Assert.True(EntryQuery.Parse("type:anims walk").Matches(clips));
        Assert.False(EntryQuery.Parse("type:anims").Matches(entry));
    }

    /// <summary>A one-second clip turning "arm" a quarter about X; with <paramref name="walk"/>, its mover goes that far along X.</summary>
    internal static ClipPose OneSecondClip(Skeleton skeleton, int walk = 0)
    {
        Quaternion quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        int Steps(float value) => (int)MathF.Round((value + 1) * 32768);
        var animation = walk == 0
            ? new SyntheticAnimation("biped_q5@biped@0@30_0", 2, 1, [AnimationTestData.Rotation("arm")],
            [[
                new Quantized(0, [Steps(0), Steps(quarter.X)], 17, 1f / 32768, -1),
                new Rebuild(3),
            ]])
            : new SyntheticAnimation("biped_q5@biped@0@30_0", 2, 1, [AnimationTestData.Rotation("arm"), new(0, 0x7E58C0A0, TrackFormat.Vector3)],
            [[
                new Quantized(0, [Steps(0), Steps(quarter.X)], 17, 1f / 32768, -1),
                new Rebuild(3),
                new Quantized(4, [0, walk * 2], 8, 0.5f, 0),
            ]]);
        (byte[] system, byte[] graphics) = AnimationTestData.Dictionary("test@lift", [animation], [new SyntheticClip("lift", 1, [(0, 0, 1, 1)])]);
        return ClipPose.Bind(ClipDictionary.Read(new ResourceData(system, graphics)).Clips[0], skeleton);
    }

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
