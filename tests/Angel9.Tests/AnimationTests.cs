using System.Numerics;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.Tests;

/// <summary>Clip dictionaries and their animations, built the way anim.rpf stores them.</summary>
public sealed class AnimationTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-anim-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly AnimationTrack[] TwoBones =
    [
        AnimationTestData.Rotation("root"),
        AnimationTestData.Rotation("arm"),
        AnimationTestData.Translation("arm"),
        new(Joaat.HashName("blink"), TrackTypes.GenericControl, TrackFormat.Float),
    ];

    private static ClipDictionary Read(SyntheticAnimation[] animations, SyntheticClip[] clips, string name = "test@dictionary")
    {
        (byte[] system, byte[] graphics) = AnimationTestData.Dictionary(name, animations, clips);
        return ClipDictionary.Read(new ResourceData(system, graphics));
    }

    private static AnimationFrames DecodeOnly(SyntheticAnimation animation) =>
        Read([animation], [new SyntheticClip("only", animation.Duration, [(0, 0, animation.Duration, 1)])]).Animations.Single().Decode();

    [Fact]
    public void Constant_channels_fill_every_frame()
    {
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f);
        var animation = new SyntheticAnimation("constants", 5, 0.4f, TwoBones,
        [[
            new ConstantQuaternion(4, turn),
            new ConstantVector(8, new Vector3(1, 2, 3)),
            new ConstantFloat(12, 0.25f),
        ]]);

        AnimationFrames frames = DecodeOnly(animation);

        Assert.Equal(5, frames.Frames);
        for (int f = 0; f < 5; f++)
        {
            Assert.Equal(Quaternion.Identity, frames.Rotation(0, f)); // no channel: w = 1
            Assert.True(MathF.Abs(Quaternion.Dot(turn, frames.Rotation(1, f))) > 0.99999f);
            Assert.Equal(new Vector3(1, 2, 3), frames.Vector(2, f));
            Assert.Equal(0.25f, frames.Scalar(3, f));
        }
    }

    [Fact]
    public void Quantized_and_indexed_channels_read_their_bits_per_frame()
    {
        int[] steps = [0, 3, 7, 1, 6];
        int[] indices = [2, 0, 1, 2, 1];
        var animation = new SyntheticAnimation("bits", 5, 0.4f, TwoBones,
        [[
            new Quantized(8, steps, 3, 0.5f, -1f),
            new Quantized(9, [5, 5, 5, 5, 5], 5, 1f, 0f),
            new Indexed(12, indices, 2, [10, 20, 30], 6, 0.1f, 1f),
        ]]);

        AnimationFrames frames = DecodeOnly(animation);

        for (int f = 0; f < 5; f++)
        {
            Assert.Equal(-1f + (steps[f] * 0.5f), frames.Vector(2, f).X, 5);
            Assert.Equal(5f, frames.Vector(2, f).Y, 5);
            Assert.Equal(1f + ((10 + (10 * indices[f])) * 0.1f), frames.Scalar(3, f), 4);
        }
    }

    [Fact]
    public void A_quaternion_component_is_rebuilt_from_the_other_three_and_normalized()
    {
        // x, y and w stored per frame; z rebuilt (class 7), then normalized (class 8).
        Quaternion[] wanted = [.. Enumerable.Range(0, 4).Select(f => Quaternion.CreateFromYawPitchRoll(0.1f * f, 0.2f, 0.3f * f))];
        wanted = [.. wanted.Select(q => q.Z < 0 ? -q : q)];
        const float step = 1f / 4096;
        int[] Steps(Func<Quaternion, float> component) => [.. wanted.Select(q => (int)MathF.Round((component(q) + 1) / step))];
        var animation = new SyntheticAnimation("rebuilt", 4, 0.3f, TwoBones,
        [[
            new Quantized(4, Steps(q => q.X), 14, step, -1),
            new Quantized(5, Steps(q => q.Y), 14, step, -1),
            new Quantized(7, Steps(q => q.W), 14, step, -1),
            new Rebuild(6),
            new Normalize(4),
        ]]);

        AnimationFrames frames = DecodeOnly(animation);

        for (int f = 0; f < 4; f++)
        {
            Quaternion q = frames.Rotation(1, f);
            Assert.Equal(1f, q.Length(), 4);
            Assert.True(MathF.Abs(Quaternion.Dot(q, wanted[f])) > 0.9999f, $"frame {f}: {q} vs {wanted[f]}");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(150)]
    public void A_curve_of_second_differences_comes_back_frame_for_frame(int frames)
    {
        // A smooth wave plus noise, crossing superblocks of 64 frames.
        var random = new Random(frames);
        int[] values = [.. Enumerable.Range(0, frames).Select(f => 5000 + (int)(2000 * MathF.Sin(f * 0.13f)) + random.Next(-40, 40))];
        var animation = new SyntheticAnimation("curve", frames, frames / 30f, TwoBones, [[new Curve(12, values, 0.001f, -2f)]]);

        AnimationFrames decoded = DecodeOnly(animation);

        for (int f = 0; f < frames; f++)
        {
            Assert.Equal(-2f + (values[f] * 0.001f), decoded.Scalar(3, f), 3);
        }
    }

    [Fact]
    public void A_curve_that_misses_its_next_anchor_is_refused()
    {
        int[] values = [.. Enumerable.Range(0, 100).Select(f => f * 3)];
        byte[] curve = AnimationTestData.EncodeCurve(values, 1, 0);
        int offsetBits = curve[4], anchorBits = curve[5];

        // Superblock 1's anchor comes after both offsets and anchor 0: change its lowest bit.
        int anchorBit = (2 * offsetBits) + anchorBits;
        curve[16 + (anchorBit >> 3)] ^= (byte)(1 << (anchorBit & 7));
        var animation = new SyntheticAnimation("damaged", 100, 3.3f, TwoBones, [[new RawCurve(12, curve)]]);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => DecodeOnly(animation));
        Assert.Contains("anchor", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Blocks_after_the_first_repeat_its_last_frame()
    {
        // 9 frames in blocks of 5: frames 0–4 and 4–8.
        int[] all = [0, 1, 2, 3, 4, 5, 6, 7, 8];
        var animation = new SyntheticAnimation("blocks", 9, 0.8f, TwoBones,
        [
            [new Quantized(12, all[..5], 4, 1, 0)],
            [new Quantized(12, all[4..], 4, 1, 0)],
        ]) { FramesPerBlock = 5 };

        AnimationFrames frames = DecodeOnly(animation);

        Assert.Equal(all.Select(v => (float)v), Enumerable.Range(0, 9).Select(f => frames.Scalar(3, f)));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(9)]
    public void Unknown_channel_classes_are_refused_with_the_class_named(int channelClass)
    {
        var animation = new SyntheticAnimation("unknown", 2, 0.1f, TwoBones, [[new ConstantFloat(12, 1), new UnknownClass(channelClass, 13)]]);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => DecodeOnly(animation));
        Assert.Contains($"class {channelClass}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dictionary_lists_its_clips_by_name_and_shares_their_animations()
    {
        var walk = new SyntheticAnimation("biped_q5@biped@0@30_0", 31, 1f, TwoBones, [[new ConstantFloat(12, 1)]]);
        var wave = new SyntheticAnimation("biped_q5@biped@0@30_1", 11, 1f / 3, TwoBones, [[new ConstantFloat(12, 2)]]);
        ClipDictionary dictionary = Read(
            [walk, wave],
            [
                new SyntheticClip("walk_start", 0.5f, [(0, 0, 0.5f, 1)]),
                new SyntheticClip("walk_loop", 0.5f, [(0, 0.5f, 1f, 1)]),
                new SyntheticClip("wave", 0.6f, [(1, 0, 1f / 3, 0.5f), (0, 0, 1, 1)]),
            ],
            "gameplay@locomotion@test");

        Assert.Equal("gameplay@locomotion@test", dictionary.Name);
        Assert.Equal(["walk_loop", "walk_start", "wave"], dictionary.Clips.Select(c => c.ShortName));
        Assert.Equal(2, dictionary.Animations.Count);
        ClipInfo wave2 = dictionary.Clips[2];
        Assert.Equal(2, wave2.Parts.Count);
        Assert.Equal(0.5f, wave2.Parts[0].Rate);
        Assert.Same(dictionary.Clips[0].Parts[0].Animation, wave2.Parts[1].Animation);
        Assert.Equal(Joaat.HashName("walk_loop"), dictionary.Clips[0].Hash);
        Assert.Equal("pack:/biped_q5@biped@0@30_0.anim", dictionary.Animations[0].Name);
        Assert.Equal("biped", AnimationCatalogue.RigOf(dictionary.Animations[0].Name));
        Assert.Equal([Joaat.HashName("root"), Joaat.HashName("arm")], dictionary.Clips[0].Bones);
    }

    [Fact]
    public void Texture_and_model_dictionaries_are_not_clip_dictionaries()
    {
        Assert.Null(ClipDictionary.TryRead(new ResourceData(TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 8, 8, 1)]).System, [])));
        (byte[] model, _) = ModelTestData.Drawable(new SyntheticDrawable("m", [ModelTestData.One(ModelTestData.Triangle())]));
        Assert.Null(ClipDictionary.TryRead(new ResourceData(model, [])));
    }

    [Fact]
    public void A_clip_poses_a_skeleton_by_bone_name_and_blends_between_frames()
    {
        Skeleton skeleton = TwoBoneSkeleton();
        Quaternion quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        var animation = new SyntheticAnimation("arm_lift", 2, 1f, [AnimationTestData.Rotation("arm"), new(0, 0x7E58C0A0, TrackFormat.Vector3)],
        [[
            new Quantized(0, [Steps(0), Steps(quarter.X)], 17, 1f / 32768, -1),
            new ConstantFloat(3, 0), // w rebuilt below
            new Rebuild(3),
            new Normalize(0),
            new Quantized(4, [0, 10], 8, 0.5f, 0), // the mover walks 5 along x
        ]]);
        ClipDictionary dictionary = Read([animation], [new SyntheticClip("lift", 1, [(0, 0, 1, 1)])]);
        ClipPose pose = ClipPose.Bind(dictionary.Clips[0], skeleton);

        Assert.Equal(new SkeletonFit(1, 1, 2), pose.Fit);
        Assert.True(pose.HasRootMotion);
        Assert.Equal(Quaternion.Identity, pose.Sample(0)[1].Rotation);
        Assert.True(MathF.Abs(Quaternion.Dot(quarter, pose.Sample(1)[1].Rotation)) > 0.9999f);
        Quaternion half = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4);
        Assert.True(MathF.Abs(Quaternion.Dot(half, pose.Sample(0.5f)[1].Rotation)) > 0.999f);
        Assert.Equal(new Vector3(0, 0, 1), pose.Sample(0.5f)[1].Translation); // not animated: rest
        Assert.Equal(new Vector3(5, 0, 0), pose.RootMotion(1).Translation);

        static int Steps(float value) => (int)MathF.Round((value + 1) * 32768);
    }

    [Fact]
    public void A_rebuilt_component_beside_a_missing_w_starts_from_the_identity()
    {
        // x and y stored, z rebuilt, no channel for w (as SKEL_Spine4 in a walk): a slight tilt,
        // not the half turn a w of 0 gave.
        var animation = new SyntheticAnimation("tilt", 2, 1f, [AnimationTestData.Rotation("arm")],
        [[
            new ConstantFloat(0, 0.025f),
            new ConstantFloat(1, -0.01f),
            new Rebuild(2),
        ]]);

        Quaternion q = DecodeOnly(animation).Rotation(0, 1);

        Assert.True(q.W > 0.999f, $"{q}");
        Assert.Equal(0, q.Z, 4);
        Assert.Equal(0.025f, q.X, 3);
    }

    [Fact]
    public void Root_motion_is_seen_from_where_and_how_the_mover_started()
    {
        // The mover faces +Y (a quarter turn about Z) from the start and walks 5 along world X:
        // seen from its start, that is 5 to its right (−Y of the character).
        Quaternion facing = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        // Bone 0 also keeps other tracks (here an unknown vector first): the mover's are taken by type.
        var animation = new SyntheticAnimation("walk_turned", 2, 1f,
            [AnimationTestData.Rotation("arm"), new(0, 0x765C7D5F, TrackFormat.Vector3), new(0, TrackTypes.MoverAbsoluteTranslation, TrackFormat.Vector3), new(0, TrackTypes.MoverAbsoluteRotation, TrackFormat.Quaternion)],
        [[
            new ConstantVector(4, new Vector3(9, 9, 9)),
            new Quantized(8, [0, 10], 8, 0.5f, 0),
            new ConstantQuaternion(12, facing),
        ]]);
        ClipDictionary dictionary = Read([animation], [new SyntheticClip("walk", 1, [(0, 0, 1, 1)])]);
        ClipPose pose = ClipPose.Bind(dictionary.Clips[0], TwoBoneSkeleton());

        Matrix4x4 start = pose.RootMotionSinceStart(0);
        Matrix4x4 end = pose.RootMotionSinceStart(1);

        Assert.True(Vector3.Distance(Vector3.Zero, start.Translation) < 1e-5f);
        Assert.True(Vector3.Distance(new Vector3(0, -5, 0), end.Translation) < 1e-3f, $"{end.Translation}");
        Assert.True(Vector3.Distance(Vector3.UnitX, Vector3.TransformNormal(Vector3.UnitX, end)) < 1e-4f); // no turn since the start
    }

    [Fact]
    public void Fits_need_most_of_a_clips_bones_and_more_than_a_shared_root()
    {
        Skeleton skeleton = new([.. Enumerable.Range(0, 40).Select(i => new SkeletonBone(i, $"b{i}", Joaat.HashName($"b{i}"), 0, i - 1, Quaternion.Identity, Vector3.UnitZ, Vector3.One))]);
        uint[] Bones(int from, int count) => [.. Enumerable.Range(from, count).Select(i => Joaat.HashName($"b{i}"))];

        Assert.True(SkeletonFit.Of(Bones(0, 10), skeleton).Fits);
        Assert.False(SkeletonFit.Of(Bones(0, 1), skeleton).Fits); // one shared bone of 40
        Assert.False(SkeletonFit.Of([.. Bones(0, 5), .. Bones(100, 10)], skeleton).Fits); // a third of its bones
        Assert.True(SkeletonFit.Of(Bones(0, 40), skeleton).Similarity > SkeletonFit.Of(Bones(0, 10), skeleton).Similarity);
    }

    [Fact]
    public void A_catalogue_finds_clip_dictionaries_among_other_resources_and_matches_skeletons()
    {
        string archive = WriteArchive(out long dictionaryOffset);
        using var source = new FileByteSource(archive);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new Angel9.Formats.Naming.ContentNamer());
        Skeleton skeleton = TwoBoneSkeleton();

        AnimationCatalogue catalogue = AnimationCatalogue.Build(source, index, archive, FileStamp.Of(archive));

        CatalogueDictionary found = Assert.Single(catalogue.Dictionaries);
        Assert.Equal(dictionaryOffset, found.EntryOffset);
        Assert.Equal("gameplay@test@arm", found.Name);
        Assert.Equal("biped", found.Rig);
        Assert.Equal(2, catalogue.Clips.Count);
        Assert.Same(found, catalogue.DictionaryAt(dictionaryOffset));
        Assert.Null(catalogue.DictionaryAt(dictionaryOffset + 16));

        IReadOnlyList<CatalogueMatch> matches = catalogue.Match(skeleton, "arm_model");
        Assert.Equal(["lift", "lower"], matches.Select(m => m.Info.ShortName));
        Assert.All(matches, m => Assert.True(m.Named)); // "arm" is in both names

        // Cached: the same answers come back without reading the archive.
        var cache = new AnimationCatalogueCache(Path.Combine(_directory, "cache"));
        AnimationCatalogue built = AnimationCatalogueCache.LoadOrBuild(source, index, cache, out bool fromCache);
        Assert.False(fromCache);
        AnimationCatalogue loaded = AnimationCatalogueCache.LoadOrBuild(source, index, cache, out fromCache);
        Assert.True(fromCache);
        Assert.Equal(built.Clips, loaded.Clips);
        Assert.Equal(built.Dictionaries, loaded.Dictionaries);
        Assert.Equal(built.BoneSets.Select(s => s.Length), loaded.BoneSets.Select(s => s.Length));

        // A changed archive is not read from the cache.
        Assert.Null(cache.TryLoad(archive, new FileStamp(source.Length + 1, DateTime.UtcNow)));
    }

    [Fact]
    public void A_damaged_cached_catalogue_is_dropped()
    {
        string archive = WriteArchive(out _);
        using var source = new FileByteSource(archive);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new Angel9.Formats.Naming.ContentNamer());
        string folder = Path.Combine(_directory, "damaged");
        var cache = new AnimationCatalogueCache(folder);
        AnimationCatalogueCache.LoadOrBuild(source, index, cache, out _);
        string file = Assert.Single(Directory.GetFiles(folder));
        byte[] bytes = File.ReadAllBytes(file);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(file, bytes);

        Assert.Null(cache.TryLoad(archive, FileStamp.Of(archive)));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Telling_words_skip_codes_and_common_words()
    {
        Assert.Equal(["dog", "poodlestandard"], AnimationCatalogue.Words("crm_dog_poodlestandard_f_00_body_00").Order());
        Assert.Contains("flamingo", AnimationCatalogue.Words("gameplay@creatures@air@bird@flamingo@land"));
    }

    /// <summary>An archive with a model, a texture dictionary and one clip dictionary; returns its path.</summary>
    private string WriteArchive(out long dictionaryOffset)
    {
        var lift = new SyntheticAnimation("biped_q5@biped@0@30_0", 2, 1, [AnimationTestData.Rotation("root"), AnimationTestData.Rotation("arm")], [[new ConstantFloat(7, 1)]]);
        (byte[] System, byte[] Graphics) clips = AnimationTestData.Dictionary("gameplay@test@arm", [lift],
            [new SyntheticClip("lift", 1, [(0, 0, 1, 1)]), new SyntheticClip("lower", 1, [(0, 0, 1, 1)])]);
        (byte[] System, byte[] Graphics) model = ModelTestData.Drawable(new SyntheticDrawable("crate", [ModelTestData.One(ModelTestData.Triangle())]));
        (byte[] System, byte[] Graphics) textures = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 8, 8, 1)]);
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive([model, clips, textures]);
        dictionaryOffset = offsets[1];
        string path = Path.Combine(_directory, $"test{Guid.NewGuid():N}.rpf");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>"root" at the origin and "arm" one unit up from it.</summary>
    internal static Skeleton TwoBoneSkeleton() => new(
    [
        new SkeletonBone(0, "root", Joaat.HashName("root"), 0, -1, Quaternion.Identity, Vector3.Zero, Vector3.One),
        new SkeletonBone(1, "arm", Joaat.HashName("arm"), 1, 0, Quaternion.Identity, new Vector3(0, 0, 1), Vector3.One),
    ]);
}
