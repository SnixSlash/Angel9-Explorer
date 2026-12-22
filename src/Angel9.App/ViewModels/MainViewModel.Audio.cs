using Angel9.Core.Archives;
using Angel9.Formats.Media;

namespace Angel9.App.ViewModels;

/// <summary>Names for the game's sounds: built once audio.rpf is scanned, then shown in its entry list, the Media tab and search.</summary>
public sealed partial class MainViewModel
{
    private AudioLibraryViewModel? _audio;

    public AudioLibraryViewModel Audio
    {
        get
        {
            if (_audio is null)
            {
                _audio = new AudioLibraryViewModel();
                _audio.NamesReady += OnAudioNamesReady;
            }

            return _audio;
        }
    }

    private void OnAudioNamesReady(string archivePath, AudioNames names)
    {
        if (FindFile(archivePath) is not { FileSource: { } source } file)
        {
            return;
        }

        // Search finds containers by the names their entries now show.
        if (file.ApplyAudioNames(names) is { } named)
        {
            SearchIndex.AddArchive(source, named);
        }

        // Said only when it named something: every archive with sound used to say "Named 0 of 54…",
        // over whatever the status bar was showing. The overview's background work lists the pass.
        if (names.Stats is { } stats && stats.RowsNamed + stats.ContainersNamed > 0)
        {
            Status = $"Sound names: {stats.RowsNamed:N0} of {stats.Rows:N0} music and streamed sounds and {stats.ContainersNamed:N0} of {stats.Containers:N0} containers in {Path.GetFileName(archivePath)} are named.";
            if (stats.RowsNamed + stats.ContainersNamed > (NamedSounds?.Stats.RowsNamed ?? 0) + (NamedSounds?.Stats.ContainersNamed ?? 0))
            {
                NamedSounds = (Path.GetFileName(archivePath), stats);
            }
        }
    }

    /// <summary>The archive whose sounds were named best (audio.rpf), for the overview; others name few or none.</summary>
    public (string Archive, AudioNameStats Stats)? NamedSounds { get; private set; }
}
