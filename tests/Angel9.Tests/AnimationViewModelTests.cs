using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Animation;

namespace Angel9.Tests;

/// <summary>The Model tab's skeleton, bones, clips and playback, and clip dictionaries in the entry list.</summary>
public sealed class AnimationViewModelTests : IDisposable
{
    private static readonly SyntheticBone[] Arm =
    [
        new("SKEL_ROOT", -1, Quaternion.Identity, Vector3.Zero),
        new("SKEL_Spine", 0, Quaternion.Identity, new Vector3(0, 0, 1)),
        new("SKEL_L_Arm", 1, Quaternion.Identity, new Vector3(0.5f, 0, 0.5f)),
    ];

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-anim-vm-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>An archive with a skinned arm model and a clip dictionary for its bones, catalogued.</summary>
    private async Task<(OpenedFileViewModel File, AnimationCatalogueViewModel Animations)> Open()
    {
        uint[] palette = [.. Arm.Select(b => Joaat.HashName(b.Name)).Order()];
        SyntheticGeometry triangle = ModelTestData.Triangle() with
        {
            Joints = [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0],
            Weights = [255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0],
        };
        (byte[] System, byte[] Graphics) model = ModelTestData.Drawable(new SyntheticDrawable("arm_model", [[new SyntheticModel([triangle]) { Palette = palette }]]) { Skeleton = Arm });
        AnimationTrack[] tracks = [.. Arm.Select(b => AnimationTestData.Rotation(b.Name))];
        var animation = new SyntheticAnimation("biped_q5@biped@0@30_0", 31, 1, tracks, [[new ConstantFloat(3, 1), new ConstantFloat(7, 1), new Quantized(8, [.. Enumerable.Range(0, 31)], 8, 0.01f, 0), new Rebuild(11)]]);
        (byte[] System, byte[] Graphics) clips = AnimationTestData.Dictionary("gameplay@arm@wave", [animation],
            [new SyntheticClip("lift", 1, [(0, 0, 1, 1)]), new SyntheticClip("lower", 0.5f, [(0, 0.5f, 1, 1)])]);
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([model, clips]);
        string path = Path.Combine(_directory, "arm.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);

        var source = new FileByteSource(path);
        var animations = new AnimationCatalogueViewModel(cache: null);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source) { Animations = animations };
        _owned.Add(file);
        _owned.Add(animations);
        await file.ScanAsync();
        animations.AddArchive(source, file.Index!);
        await animations.Building;
        file.ApplyCatalogue(animations.CatalogueOf(path)!);
        return (file, animations);
    }

    private static async Task ShowModel(OpenedFileViewModel file)
    {
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Category == EntryCategory.Models);
        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;
        await file.ModelPreview.Decoding;
        await file.ModelPreview.Matching;
    }

    [Fact]
    public async Task A_clip_dictionary_is_named_typed_and_counted_once_catalogued()
    {
        (OpenedFileViewModel file, _) = await Open();

        EntryRowViewModel row = Assert.Single(file.VisibleEntries, r => r.Entry.Category == EntryCategory.Animations);
        Assert.Equal("gameplay@arm@wave.rsc", row.Name);
        Assert.Equal("Clip dictionary", row.Kind);
        Assert.Contains(file.Categories, c => c.Category == EntryCategory.Animations && c.Count == 1);
    }

    [Fact]
    public async Task A_model_lists_its_bones_and_the_clips_that_fit_it()
    {
        (OpenedFileViewModel file, _) = await Open();
        await ShowModel(file);
        ModelPreviewViewModel preview = file.ModelPreview;

        Assert.True(preview.HasSkeleton);
        Assert.Equal(["SKEL_ROOT", "SKEL_Spine", "SKEL_L_Arm"], preview.Bones.Select(b => b.Name));
        Assert.Equal([0, 12, 24], preview.Bones.Select(b => b.Indent));
        Assert.Equal(["lift", "lower"], preview.Clips.Select(c => c.Name));
        Assert.All(preview.Clips, c => Assert.True(c.FitsModel));
        Assert.Contains("2 of 2 clips fit this skeleton", preview.ClipsCaption);

        preview.SelectedBone = preview.Bones[2];
        Assert.True(preview.ShowBones);
        Assert.Equal(2, preview.Player.SelectedBone);
        Assert.True(preview.Player.ShowBones);

        preview.ClipFilter = "lift";
        Assert.Equal(["lift"], preview.VisibleClips.Select(c => c.Name));
        preview.ClipFilter = "arm -lift";
        Assert.Equal(["lower"], preview.VisibleClips.Select(c => c.Name));
    }

    [Fact]
    public async Task Picking_a_clip_plays_it_and_the_timeline_seeks_the_player()
    {
        (OpenedFileViewModel file, _) = await Open();
        await ShowModel(file);
        ModelPreviewViewModel preview = file.ModelPreview;

        preview.SelectedClip = preview.Clips[0];
        await preview.ClipLoading;

        Assert.NotNull(preview.Clip);
        Assert.Same(preview.Clip, preview.Player.Clip);
        Assert.True(preview.IsPlaying);
        Assert.True(preview.Player.IsPlaying);
        Assert.Equal(1, preview.Duration, 3);
        Assert.Contains("frames a second, moves 3 of the skeleton's 3 bones", preview.ClipCaption);

        preview.IsPlaying = false;
        preview.Time = 0.5;
        Assert.Equal(0.5, preview.Player.Time, 3);
        Assert.StartsWith(0.5.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture), preview.TimeText, StringComparison.Ordinal);
        preview.StepCommand.Execute("forward");
        Assert.Equal(0.5 + (1.0 / 30), preview.Player.Time, 3);
        preview.Speed = 0.25;
        preview.Loop = false;
        Assert.Equal((0.25f, false), (preview.Player.Speed, preview.Player.Loop));

        string glb = Path.Combine(Path.GetTempPath(), $"angel9-arm-{Guid.NewGuid():N}.glb");
        try
        {
            string message = await preview.ExportAsync(glb, glb: true);
            Assert.Contains("with the clip lift", message);
            Assert.Contains("\"animations\"", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(glb)));
        }
        finally
        {
            File.Delete(glb);
        }
    }

    [Fact]
    public async Task A_selected_clip_dictionary_plays_on_the_last_model_with_a_skeleton()
    {
        (OpenedFileViewModel file, AnimationCatalogueViewModel animations) = await Open();
        await ShowModel(file);
        Assert.Equal("arm_model", animations.Target?.Name);

        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Category == EntryCategory.Animations);
        await file.ModelLoading;
        ModelPreviewViewModel preview = file.ModelPreview;

        Assert.True(preview.ShowingDictionary);
        Assert.True(preview.HasContent);
        Assert.False(preview.HasDrawables);
        Assert.Same(animations.Target, preview.Model);
        Assert.Contains("clip dictionary, 2 clips playing 1 animations.", preview.Caption);
        Assert.Contains("Playing on arm_model", preview.ModelCaption);
        Assert.Equal(["lift", "lower"], preview.Clips.Select(c => c.Name));
        Assert.Contains("2 fit arm_model", preview.ClipsCaption);
        await preview.ClipLoading;
        Assert.NotNull(preview.Clip);
    }

    [Fact]
    public async Task Without_any_model_a_clip_dictionary_says_what_to_open()
    {
        (OpenedFileViewModel file, _) = await Open();
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Category == EntryCategory.Animations);
        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;

        Assert.Null(file.ModelPreview.Model);
        Assert.Contains("made for “biped”", file.ModelPreview.ModelCaption);
        Assert.Equal(2, file.ModelPreview.Clips.Count);
    }
}
