using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Formats.Characters;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.App.ViewModels;

/// <summary>The Model tab showing a groom (strand hair, a beard, brows, lashes or fur) on its own.</summary>
public sealed partial class ModelPreviewViewModel
{
    /// <summary>A plain hair colour (sRGB): grooms keep none (the game picks one per character).</summary>
    public static readonly Vector4 HairColour = new(0.20f, 0.14f, 0.10f, 1);

    /// <summary>A groom is shown on its own.</summary>
    [ObservableProperty]
    public partial bool ShowingGroom { get; private set; }

    partial void OnShowingGroomChanged(bool value) => OnPropertyChanged(nameof(HasContent));

    /// <summary>Shows a groom's strands at rest, as ribbons.</summary>
    public async Task ShowGroomAsync(ResourceData resource, string caption)
    {
        LeavePhysics();
        LeaveAssembly();
        _resource = null;
        _archivePath = null;
        _entryOffset = -1;
        int version = ++_version;
        ShowingDictionary = false;
        Caption = caption;
        Drawables = [];
        OnPropertyChanged(nameof(HasDrawables));
        SelectedDrawable = null;
        Wearers = [];
        ModelCaption = "Reading the groom's strands…";
        try
        {
            (Groom groom, Model model) = await Task.Run(() =>
            {
                Groom read = Groom.Read(resource);
                ModelMesh strands = GroomMesh.Build(read, "strands", 0, skinned: false);
                return (read, new Model("groom", [strands], [new ModelMaterial("hair", Color: HairColour)]));
            });
            if (version != _version)
            {
                return;
            }

            ShowingGroom = true;
            Model = model;
            Details = BuildDetails(model);
            int drawn = model.VertexCount / (groom.PointsPerStrand * 2);
            ModelCaption = $"A groom: {groom.Strands:N0} guide strands of {groom.PointsPerStrand} points on {groom.TriangleCount:N0} root triangles, "
                + $"following {groom.Bones.Length} bones; the game grows {groom.GrownStrands:N0} strands from them, {drawn:N0} are drawn here (wider, in a plain colour).";
        }
        catch (InvalidDataException ex)
        {
            if (version == _version)
            {
                ModelCaption = $"Could not read the groom: {ex.Message}";
            }
        }
    }
}
