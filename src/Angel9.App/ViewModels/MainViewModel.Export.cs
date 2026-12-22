using Angel9.Core.Archives;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Angel9.App.ViewModels;

/// <summary>The export format chosen in the Export menu, and the batch export jobs.</summary>
public sealed partial class MainViewModel
{
    private JobsViewModel? _jobs;

    /// <summary>How models are exported: GLB, FBX or OBJ.</summary>
    [ObservableProperty]
    public partial ModelFileFormat ExportModelFormat { get; set; } = ModelFileFormat.Glb;

    /// <summary>Models as GLB. Setting it false picks OBJ (as the Settings window's two choices did).</summary>
    public bool ExportModelsAsGlb
    {
        get => ExportModelFormat == ModelFileFormat.Glb;
        set
        {
            if (value)
            {
                ExportModelFormat = ModelFileFormat.Glb;
            }
            else if (ExportModelFormat == ModelFileFormat.Glb)
            {
                ExportModelFormat = ModelFileFormat.Obj;
            }
        }
    }

    public bool ExportModelsAsObj
    {
        get => ExportModelFormat == ModelFileFormat.Obj;
        set
        {
            if (value)
            {
                ExportModelFormat = ModelFileFormat.Obj;
            }
        }
    }

    public bool ExportModelsAsFbx
    {
        get => ExportModelFormat == ModelFileFormat.Fbx;
        set
        {
            if (value)
            {
                ExportModelFormat = ModelFileFormat.Fbx;
            }
        }
    }

    /// <summary>The batch exports in the jobs folder; made (and interrupted jobs resumed) when first asked for.</summary>
    public JobsViewModel Jobs => _jobs ??= new JobsViewModel(ExportJob.DefaultRoot, this);

    /// <summary>The index of an open archive, so a job need not load it again.</summary>
    internal ArchiveIndex? IndexOf(string path) =>
        Files.FirstOrDefault(f => f.IsArchive && string.Equals(f.Path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))?.Index;

    partial void OnExportModelFormatChanged(ModelFileFormat value)
    {
        OnPropertyChanged(nameof(ExportModelsAsGlb));
        OnPropertyChanged(nameof(ExportModelsAsObj));
        OnPropertyChanged(nameof(ExportModelsAsFbx));
        OnPropertyChanged(nameof(ExportOptions));
    }
}
