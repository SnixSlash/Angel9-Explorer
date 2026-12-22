using System.Buffers.Binary;
using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Characters;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.Tests;

/// <summary>Grooms (strand hair and fur): read as the game stores them and drawn as ribbons.</summary>
public sealed class GroomTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-grooms-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void A_groom_reads_its_guides_roots_and_bones()
    {
        (byte[] system, byte[] graphics) = GroomTestData.Patch(grow: 10);

        Groom groom = Assert.IsType<Groom>(Groom.TryRead(new ResourceData(system, graphics)));

        Assert.Equal(9, groom.Strands);
        Assert.Equal(4, groom.PointsPerStrand);
        Assert.Equal(8, groom.TriangleCount);
        Assert.Equal([Joaat.HashName("SKEL_Head"), Joaat.HashName("SKEL_Neck_1")], groom.Bones);
        Assert.Equal(9 + 80, groom.GrownStrands);
        Assert.Equal(0.0002f, groom.StrandWidth, 5);
        Vector4 tip = groom.Points[(8 * 4) + 3]; // the last guide's tip: 2 cm, 2 cm, 5 cm up
        Assert.Equal(0.02f, tip.X, 3);
        Assert.Equal(0.02f, tip.Y, 3);
        Assert.Equal(1.65f, tip.Z, 2);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], groom.BoneIndices[..8].Select(b => (int)b));
        Assert.Equal(255, groom.BoneWeights[..8].Sum(w => w));
    }

    [Fact]
    public void Other_resources_and_broken_grooms_are_told_apart()
    {
        (byte[] cloth, byte[] clothGraphics) = GroomTestData.Patch();
        cloth[0x1A] = 2; // the same family, but cloth
        Assert.Null(Groom.TryRead(new ResourceData(cloth, clothGraphics)));
        Assert.False(Groom.IsGroom(new byte[0x100]));

        (byte[] system, byte[] graphics) = GroomTestData.Patch();
        int triangles = (int)BinaryPrimitives.ReadUInt32LittleEndian(graphics.AsSpan(0x30 + (4 * 4)));
        BinaryPrimitives.WriteUInt16LittleEndian(graphics.AsSpan(triangles), 99); // a root on a guide that is not there
        Assert.Throws<InvalidDataException>(() => Groom.Read(new ResourceData(system, graphics)));
    }

    [Fact]
    public void Strands_become_ribbons_along_the_guides_that_follow_their_bones()
    {
        (byte[] system, byte[] graphics) = GroomTestData.Patch(grow: 10);
        Groom groom = Groom.Read(new ResourceData(system, graphics));

        ModelMesh mesh = GroomMesh.Build(groom, "hair", 0);

        int strands = mesh.Positions.Length / (4 * 2);
        Assert.Equal(9 + 80, strands); // the guides and every grown strand fit the budget
        Assert.Equal(strands * 3 * 6, mesh.Indices.Length);
        for (int p = 0; p < 4; p++)
        {
            // The first guide's ribbon is centred on its points.
            Vector3 middle = (mesh.Positions[p * 2] + mesh.Positions[(p * 2) + 1]) / 2;
            Assert.True(Vector3.Distance(new Vector3(0, 0, 1.6f + (p * 0.05f / 3)), middle) < 1e-3f, $"{middle}");
        }

        Assert.True(Vector3.Distance(mesh.Positions[0], mesh.Positions[1]) > groom.StrandWidth); // drawn wider than one game strand
        MeshSkin skin = Assert.IsType<MeshSkin>(mesh.Skin);
        Assert.Equal(groom.Bones, skin.Palette);
        Assert.Equal(8, skin.Influences);
        for (int v = 0; v < skin.VertexCount; v++)
        {
            Assert.InRange(skin.Weights.AsSpan(v * 8, 8).ToArray().Sum(w => w), 250, 260);
        }

        // A strand grown between the left and right columns follows both bones.
        int grown = (9 * 8) + (5 * 8 * 8); // first vertex of a strand of the second triangle row
        Assert.Contains(skin.Joints.AsSpan(grown * 8, 8).ToArray().Zip(skin.Weights.AsSpan(grown * 8, 8).ToArray()), j => j.First == 1 && j.Second > 0);
        Assert.All(mesh.Normals!, n => Assert.Equal(1, n.Length(), 3));
    }

    [Fact]
    public void A_small_budget_draws_fewer_and_wider_strands()
    {
        (byte[] system, byte[] graphics) = GroomTestData.Patch(grow: 200);
        Groom groom = Groom.Read(new ResourceData(system, graphics));

        ModelMesh all = GroomMesh.Build(groom, "hair", 0, vertexBudget: 1_000_000);
        ModelMesh few = GroomMesh.Build(groom, "hair", 0, vertexBudget: 400, skinned: false);

        Assert.Equal(9 + 1600, all.Positions.Length / 8);
        Assert.InRange(few.Positions.Length, 8 * 9, 400);
        Assert.Null(few.Skin);
        float Width(ModelMesh m) => Vector3.Distance(m.Positions[0], m.Positions[1]);
        Assert.True(Width(few) > Width(all) * 2);
    }

    [Fact]
    public async Task A_groom_selected_in_an_archive_shows_in_the_model_tab()
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([GroomTestData.Patch()]);
        string path = Path.Combine(_directory, "grooms.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(200, seed: 5)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source);
        _owned.Add(file);
        await file.ScanAsync();

        file.SelectedEntry = file.VisibleEntries.First(r => r.Entry.Kind == FileKind.Resource);
        await file.ShowTabAsync(PreviewTab.Model);
        ModelPreviewViewModel preview = file.ModelPreview;

        Assert.True(preview.ShowingGroom, $"{preview.Caption} / {preview.ModelCaption}");
        Assert.True(preview.HasContent);
        Model model = Assert.IsType<Model>(preview.Model);
        Assert.Single(model.Meshes);
        Assert.Contains("9 guide strands of 4 points", preview.ModelCaption, StringComparison.Ordinal);
    }
}
