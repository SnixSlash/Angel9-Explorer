using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;
using Angel9.Render.Scene;

namespace Angel9.App.ViewModels;

/// <summary>A bone in the Model tab's list, indented under its parent.</summary>
public sealed record BoneRowViewModel(SkeletonBone Bone, int Depth, string? ParentName)
{
    public string Name => Bone.DisplayName;

    /// <summary>Left indent in pixels.</summary>
    public double Indent => Depth * 12;

    public string Details => $"#{Bone.Index}, hash 0x{Bone.Hash:X8}, tag {Bone.Tag}" + (ParentName is null ? ", root" : $", under {ParentName}");

    public override string ToString() => Name;
}

/// <summary>A clip in the Model tab's list: one that fits the model's skeleton, or one of a selected dictionary.</summary>
public sealed class ClipRowViewModel
{
    private ClipRowViewModel(string name, string dictionary, float duration, SkeletonFit? fit)
    {
        Name = name;
        Dictionary = dictionary;
        DurationSeconds = duration;
        Fit = fit;
    }

    /// <summary>"idle_a".</summary>
    public string Name { get; }

    /// <summary>"ambient@scenarios@creatures@land@mammal@dog@medium@begging@idle".</summary>
    public string Dictionary { get; }

    public float DurationSeconds { get; }

    public SkeletonFit? Fit { get; }

    public string Duration => DurationSeconds.ToString("0.00 s", CultureInfo.CurrentCulture);

    /// <summary>"94 of 98 bones", or empty when no skeleton is shown.</summary>
    public string FitText => Fit is { } fit ? $"{fit.Matched} of {fit.Animated} bones" : string.Empty;

    public bool FitsModel => Fit?.Fits ?? false;

    /// <summary>Where the clip is, to read it: a catalogued archive's entry…</summary>
    internal (AnimationCatalogue Catalogue, long Offset, string ClipName)? Catalogued { get; private init; }

    /// <summary>…or a dictionary already read.</summary>
    internal ClipInfo? Clip { get; private init; }

    /// <summary>For the filter: dictionary and clip name.</summary>
    internal string SearchText => $"{Dictionary}/{Name}";

    public static ClipRowViewModel From(CatalogueMatch match) => new(match.Info.ShortName, match.Dictionary.Name, match.Info.Duration, match.Fit)
    {
        Catalogued = (match.Catalogue, match.Dictionary.EntryOffset, match.Info.Name),
    };

    public static ClipRowViewModel From(ClipDictionary dictionary, ClipInfo clip, Skeleton? skeleton) =>
        new(clip.ShortName, dictionary.Name, clip.Duration, skeleton is null ? null : SkeletonFit.Of(clip.Bones, skeleton)) { Clip = clip };

    public override string ToString() => $"{Name}, {Dictionary}, {Duration}";
}

/// <summary>The Model tab's skeleton, its bones, the clips that fit it, and playing one.</summary>
public sealed partial class ModelPreviewViewModel
{
    /// <summary>Playback speeds offered.</summary>
    public static IReadOnlyList<double> Speeds { get; } = [0.1, 0.25, 0.5, 1, 1.5, 2];

    private readonly Dictionary<ClipAnimation, AnimationFrames> _decoded = [];

    // Skeletons found for models that do not carry theirs, by model name: a model decoded again
    // (once its textures are found, at another level of detail) gets it at once.
    private readonly Dictionary<string, FoundSkeleton?> _found = [];
    private AnimationCatalogueViewModel? _animations;
    private int _clipVersion;
    private int _matchVersion;
    private bool _timeFromPlayer;
    private long _lastTick;
    private string? _searchedFor;

    /// <summary>What the view plays; the viewport draws from it.</summary>
    public AnimationPlayer Player { get; } = new();

    /// <summary>The clips of every open archive, and the model a selected clip dictionary plays on.</summary>
    public AnimationCatalogueViewModel? Animations
    {
        get => _animations;
        set
        {
            if (ReferenceEquals(_animations, value))
            {
                return;
            }

            if (_animations is not null)
            {
                _animations.PropertyChanged -= OnAnimationsChanged;
            }

            _animations = value;
            if (_animations is not null)
            {
                _animations.PropertyChanged += OnAnimationsChanged;
            }

            UpdateMatches();
        }
    }

    /// <summary>Finds the skeleton of a model that does not carry it (its archive's fragments are searched); null to not search.</summary>
    public Func<Model, CancellationToken, Task<FoundSkeleton?>>? FindSkeleton { get; set; }

    [ObservableProperty]
    public partial Skeleton? Skeleton { get; private set; }

    [ObservableProperty]
    public partial string SkeletonCaption { get; private set; } = "No model is shown.";

    [ObservableProperty]
    public partial IReadOnlyList<BoneRowViewModel> Bones { get; private set; } = [];

    [ObservableProperty]
    public partial BoneRowViewModel? SelectedBone { get; set; }

    [ObservableProperty]
    public partial bool ShowBones { get; set; }

    /// <summary>Every clip offered: those fitting the skeleton, or a selected dictionary's.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ClipRowViewModel> Clips { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<ClipRowViewModel> VisibleClips { get; private set; } = [];

    [ObservableProperty]
    public partial string ClipFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ClipRowViewModel? SelectedClip { get; set; }

    [ObservableProperty]
    public partial string ClipsCaption { get; private set; } = string.Empty;

    /// <summary>A clip dictionary is shown (selected in the entry list), not the clips that fit a model.</summary>
    [ObservableProperty]
    public partial bool ShowingDictionary { get; private set; }

    /// <summary>The clip being played, bound to the skeleton.</summary>
    [ObservableProperty]
    public partial ClipPose? Clip { get; private set; }

    [ObservableProperty]
    public partial string ClipCaption { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    /// <summary>Seconds into the clip; setting it seeks.</summary>
    [ObservableProperty]
    public partial double Time { get; set; }

    [ObservableProperty]
    public partial double Duration { get; private set; }

    [ObservableProperty]
    public partial double Speed { get; set; } = 1;

    [ObservableProperty]
    public partial bool Loop { get; set; } = true;

    [ObservableProperty]
    public partial string TimeText { get; private set; } = string.Empty;

    public bool HasClip => Clip is not null;

    public bool HasSkeleton => Skeleton is not null;

    /// <summary>Something to show: drawables, or a clip dictionary.</summary>
    public bool HasContent => HasDrawables || ShowingDictionary || ShowingPhysics || ShowingCharacter || ShowingGroom;

    /// <summary>Finishes when the selected clip has been read and bound (or failed).</summary>
    public Task ClipLoading { get; private set; } = Task.CompletedTask;

    /// <summary>Finishes when the clips that fit the skeleton have been listed.</summary>
    public Task Matching { get; private set; } = Task.CompletedTask;

    /// <summary>Finishes when a skeleton has been looked for.</summary>
    public Task SkeletonSearch { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Shows a clip dictionary's clips, to play on the model last shown with a skeleton (in any
    /// archive), kept in view.
    /// </summary>
    public void ShowClipDictionary(ClipDictionary dictionary, string caption)
    {
        LeavePhysics();
        _resource = null;
        _version++;
        Drawables = [];
        OnPropertyChanged(nameof(HasDrawables));
        SelectedDrawable = null;
        ShowingDictionary = true;
        Model? target = _animations?.Target;
        Caption = caption;
        if (!ReferenceEquals(Model, target))
        {
            Model = target;
        }

        ModelCaption = target is null
            ? $"Its clips were made for {RigText(dictionary)}. Open a model with a skeleton (an animal, a person's body, a vehicle) and select this dictionary again to play them on it."
            : $"Playing on {target.Name}{(_animations?.TargetSource is { } from ? $" from {from}" : string.Empty)}, the last model shown with a skeleton. Clips made for {RigText(dictionary)}.";
        Clips = [.. dictionary.Clips.Select(clip => ClipRowViewModel.From(dictionary, clip, Skeleton))];
        ClipsCaption = $"{dictionary.Clips.Count:N0} clips in {dictionary.Name}"
            + (Skeleton is null ? "." : $"; {Clips.Count(c => c.FitsModel):N0} fit {Model?.Name}.")
            + (dictionary.Notes.Count == 0 ? string.Empty : " " + string.Join(" ", dictionary.Notes));
        SelectedClip = Clips.FirstOrDefault(c => c.FitsModel) ?? Clips.FirstOrDefault();
    }

    private static string RigText(ClipDictionary dictionary) =>
        dictionary.Animations.Select(a => AnimationCatalogue.RigOf(a.Name)).FirstOrDefault(r => r is not null) is { } rig ? $"“{rig}”" : "a rig it does not name";

    [RelayCommand]
    private void PlayPause()
    {
        if (Clip is not null)
        {
            IsPlaying = !IsPlaying;
        }
    }

    [RelayCommand]
    private void Rewind() => Time = 0;

    /// <summary>One frame (a thirtieth of a second) forward or back, paused.</summary>
    [RelayCommand]
    private void Step(string? direction)
    {
        if (Clip is null)
        {
            return;
        }

        IsPlaying = false;
        double step = 1.0 / ModelExport.AnimationRate;
        Time = Math.Clamp(Time + (direction == "back" ? -step : step), 0, Duration);
    }

    partial void OnShowingDictionaryChanged(bool value) => OnPropertyChanged(nameof(HasContent));

    partial void OnShowBonesChanged(bool value) => Player.ShowBones = value;

    partial void OnSelectedBoneChanged(BoneRowViewModel? value)
    {
        Player.SelectedBone = value?.Bone.Index ?? -1;
        if (value is not null)
        {
            ShowBones = true; // picking a bone means wanting to see it
        }
    }

    partial void OnIsPlayingChanged(bool value) => Player.IsPlaying = value;

    partial void OnSpeedChanged(double value) => Player.Speed = (float)value;

    partial void OnLoopChanged(bool value) => Player.Loop = value;

    partial void OnTimeChanged(double value)
    {
        if (!_timeFromPlayer)
        {
            Player.Time = value;
        }

        UpdateTimeText();
    }

    partial void OnClipFilterChanged(string value) => ApplyClipFilter();

    partial void OnClipsChanged(IReadOnlyList<ClipRowViewModel> value) => ApplyClipFilter();

    partial void OnSkeletonChanged(Skeleton? value)
    {
        OnPropertyChanged(nameof(HasSkeleton));
        Bones = value is null ? [] : BoneRows(value);
        SelectedBone = null;
    }

    partial void OnClipChanged(ClipPose? value)
    {
        OnPropertyChanged(nameof(HasClip));
        Duration = value?.Duration ?? 0;
        Player.Clip = value;
        SetTimeFromPlayer(0);
        IsPlaying = value is not null;
        Player.IsPlaying = IsPlaying;
    }

    partial void OnSelectedClipChanged(ClipRowViewModel? value) => ClipLoading = LoadClipAsync(value);

    private static BoneRowViewModel[] BoneRows(Skeleton skeleton)
    {
        var depth = new int[skeleton.Count];
        var rows = new BoneRowViewModel[skeleton.Count];
        foreach (SkeletonBone bone in skeleton.Bones)
        {
            depth[bone.Index] = bone.Parent >= 0 ? depth[bone.Parent] + 1 : 0;
            rows[bone.Index] = new BoneRowViewModel(bone, Math.Min(depth[bone.Index], 24), bone.Parent >= 0 ? skeleton.Bones[bone.Parent].DisplayName : null);
        }

        return rows;
    }

    /// <summary>A new model: its skeleton (found elsewhere if it does not carry it), its bones and its clips.</summary>
    private void OnModelChangedForAnimation(Model? model)
    {

        Skeleton = model?.Skeleton;
        if (model is null)
        {
            SkeletonCaption = "No model is shown.";
            Clip = null;
            if (!ShowingDictionary)
            {
                Clips = [];
                ClipsCaption = string.Empty;
            }

            return;
        }

        // A clip bound to the old skeleton is bound again to the new one.
        if (Clip is { } playing && model.Skeleton is { } skeleton && !ReferenceEquals(playing.Skeleton, skeleton))
        {
            ClipLoading = LoadClipAsync(SelectedClip);
        }

        if (model.Skeleton is not null && !ShowingDictionary && _animations is not null)
        {
            _animations.Target = model;
            _animations.TargetSource = _archivePath is null ? null : System.IO.Path.GetFileName(_archivePath);
        }

        SkeletonCaption = Describe(model);
        UpdateMatches();

        // Skinned to bones it does not carry: look for them once per model.
        if (model.IsSkinned && !SkeletonFinder.HasWhatItNeeds(model) && !ShowingDictionary)
        {
            if (_found.TryGetValue(model.Name, out FoundSkeleton? known))
            {
                ApplyFound(model, known);
            }
            else if (FindSkeleton is { } find && _searchedFor != model.Name)
            {
                _searchedFor = model.Name;
                SkeletonCaption = $"{Describe(model)} Looking for the skeleton its meshes are skinned to…";
                SkeletonSearch = SearchAsync(model, find);
            }
        }
    }

    private async Task SearchAsync(Model model, Func<Model, CancellationToken, Task<FoundSkeleton?>> find)
    {
        FoundSkeleton? found;
        try
        {
            found = await find(model, CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            found = null;
        }

        _found[model.Name] = found;

        // The model may have been decoded again meanwhile (its textures found): it is the same one.
        if (Model is { } current && current.Name == model.Name && !SkeletonFinder.HasWhatItNeeds(current))
        {
            ApplyFound(current, found);
        }
    }

    private void ApplyFound(Model model, FoundSkeleton? found)
    {
        if (found is null)
        {
            SkeletonCaption = $"{Describe(model)} No skeleton in this archive has more of the bones its meshes name.";
            return;
        }

        string from = $" From {found.Source}, which has {found.Covered:N0} of the {found.Wanted:N0} bones its meshes name"
            + (found.Covered < found.Wanted ? "; the others follow the nearest bone." : ".");
        if (ReferenceEquals(model.Skeleton, found.Skeleton))
        {
            SkeletonCaption = Describe(model) + from; // already applied (it does not have every bone)
            return;
        }

        Model = model.WithSkeleton(found.Skeleton);
        SkeletonCaption = Describe(Model!) + from;
    }

    private static string Describe(Model model)
    {
        if (model.Skeleton is not { } skeleton)
        {
            return model.IsSkinned ? "Its meshes are skinned, but it carries no skeleton." : "It has no skeleton.";
        }

        int roots = skeleton.Bones.Count(b => b.Parent < 0);
        return $"Skeleton: {skeleton.Count:N0} bones{(roots > 1 ? $", {roots} roots" : string.Empty)}."
            + (model.IsSkinned ? string.Empty : " No mesh follows it.");
    }

    /// <summary>Lists the clips of every catalogue that fit the skeleton, in the background.</summary>
    private void UpdateMatches()
    {
        if (ShowingDictionary)
        {
            return;
        }

        int version = ++_matchVersion;
        if (Skeleton is not { } skeleton || Model is not { } model)
        {
            Clips = [];
            ClipsCaption = Model is null ? string.Empty : "Clips are listed for models with a skeleton.";
            return;
        }

        if (_animations is not { } animations || animations.Catalogues.Count == 0)
        {
            ClipsCaption = _animations is { IsBuilding: true }
                ? "Finding the clips in the open archives…"
                : "Open the game folder (or anim.rpf) to list the clips that fit this skeleton.";
            Clips = [];
            return;
        }

        ClipsCaption = "Matching clips…";
        Matching = MatchAsync(animations, skeleton, model.Name, version);
    }

    private async Task MatchAsync(AnimationCatalogueViewModel animations, Skeleton skeleton, string name, int version)
    {
        (ClipRowViewModel[] rows, int total) = await Task.Run(() =>
        {
            IReadOnlyList<CatalogueMatch> matches = animations.Match(skeleton, name);
            return (matches.Select(ClipRowViewModel.From).ToArray(), animations.ClipCount);
        });
        if (version != _matchVersion)
        {
            return;
        }

        Clips = rows;
        ClipsCaption = rows.Length == 0
            ? $"None of the {total:N0} clips in the open archives fits this skeleton."
            : $"{rows.Length:N0} of {total:N0} clips fit this skeleton; those made for it first.";
    }

    private void OnAnimationsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AnimationCatalogueViewModel.Catalogues) or nameof(AnimationCatalogueViewModel.IsBuilding))
        {
            UpdateMatches();
        }
    }

    /// <summary>Every word must appear in the dictionary or clip name; a word starting with "-" must not.</summary>
    private void ApplyClipFilter()
    {
        string[] words = ClipFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] wanted = [.. words.Where(w => !w.StartsWith('-'))];
        string[] unwanted = [.. words.Where(w => w.Length > 1 && w.StartsWith('-')).Select(w => w[1..])];
        VisibleClips = words.Length == 0
            ? Clips
            : [.. Clips.Where(row => wanted.All(w => row.SearchText.Contains(w, StringComparison.OrdinalIgnoreCase))
                && !unwanted.Any(w => row.SearchText.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    private async Task LoadClipAsync(ClipRowViewModel? row)
    {
        int version = ++_clipVersion;
        if (row is null || Skeleton is not { } skeleton)
        {
            Clip = null;
            ClipCaption = row is null ? string.Empty : "Clips play on a model with a skeleton.";
            return;
        }

        ClipCaption = $"Reading {row.Name}…";
        AnimationCatalogueViewModel? animations = _animations;
        try
        {
            ClipPose pose = await Task.Run(() =>
            {
                ClipInfo clip = row.Clip
                    ?? (row.Catalogued is { } at && animations is not null
                        ? animations.ReadDictionary(at.Catalogue, at.Offset).Clips.FirstOrDefault(c => c.Name == at.ClipName)
                        : null)
                    ?? throw new InvalidDataException($"{row.Name} is no longer in its dictionary.");
                lock (_decoded)
                {
                    if (_decoded.Count > 512)
                    {
                        _decoded.Clear();
                    }

                    return ClipPose.Bind(clip, skeleton, _decoded, DrivenBones(skeleton));
                }
            });
            if (version != _clipVersion)
            {
                return;
            }

            Clip = pose;
            ClipAnimation first = pose.Clip.Parts[0].Animation;
            double rate = first.Duration > 0 ? (first.Frames - 1) / first.Duration : 0;
            ClipCaption = $"{row.Dictionary} / {row.Name}: {pose.Duration:0.00} s at {rate:0} frames a second, moves {pose.Fit.Matched:N0} of the skeleton's {skeleton.Count:N0} bones"
                + (pose.Fit.Animated > pose.Fit.Matched ? $" ({pose.Fit.Animated - pose.Fit.Matched:N0} of its bones are not in this skeleton)" : string.Empty)
                + (pose.HasRootMotion ? ". It moves the character along: tick \"Move with the clip\" to see it walk (and to export it so)." : ".");
        }
        catch (InvalidDataException ex)
        {
            if (version == _clipVersion)
            {
                Clip = null;
                ClipCaption = $"Could not play {row.Name}: {ex.Message}";
            }
        }
    }

    /// <summary>The player moved on (render thread): show it, a few times a second, without seeking back.</summary>
    private void OnPlayerAdvanced(double time, bool ended)
    {
        long now = Environment.TickCount64;
        if (!ended && now - Interlocked.Read(ref _lastTick) < 50)
        {
            return;
        }

        Interlocked.Exchange(ref _lastTick, now);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            SetTimeFromPlayer(Player.Time);
            if (ended)
            {
                IsPlaying = false;
            }
        });
    }

    private void SetTimeFromPlayer(double time)
    {
        _timeFromPlayer = true;
        try
        {
            Time = time;
        }
        finally
        {
            _timeFromPlayer = false;
        }

        UpdateTimeText();
    }

    private void UpdateTimeText()
    {
        if (Clip is not { } clip)
        {
            TimeText = string.Empty;
            return;
        }

        int frames = Math.Max(1, (int)MathF.Round(clip.Duration * ModelExport.AnimationRate));
        int frame = (int)Math.Round(Time * ModelExport.AnimationRate);
        TimeText = string.Create(CultureInfo.CurrentCulture, $"{Time:0.00} / {clip.Duration:0.00} s · frame {frame} of {frames}");
    }
}
